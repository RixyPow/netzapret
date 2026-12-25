using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using NetZapret.ModApi;

namespace SampleMod;

/// <summary>Личные настройки мода, сохраняемые в <c>mods\sample-mod\data\settings.json</c>.</summary>
internal sealed record SampleModSettings
{
    public string Greeting { get; init; } = "Привет из стороннего мода NetZapret!";

    public int Clicks { get; init; }

    public bool ShowBadge { get; init; }
}

/// <summary>
/// Образец мода для NetZapret: демонстрирует вкладку между существующими разделами,
/// векторную иконку, фабрику элементов ModUi, кнопку в боковом меню, плитку на «Главной»,
/// пункт в меню трея, задачу в Ctrl+K, проверку в «Диагностике» и хуки sing-box / winws2.
/// </summary>
public sealed class SampleModEntry : IMod, ISupervisorMod
{
    // Векторный SVG-путь четырёхлучевой звезды — отображается и в меню, и на кнопках.
    private const string SparkleSvg =
        "M 12,1 L 14.8,9.2 L 23,12 L 14.8,14.8 L 12,23 L 9.2,14.8 L 1,12 L 9.2,9.2 Z";

    private IModContext? _context;
    private SampleModSettings _settings = new();
    private TextBlock? _greetingLabel;
    private TextBlock? _themeLabel;
    private TextBlock? _counterLabel;

    public void Initialize(IModContext context)
    {
        _context = context;
        _settings = LoadSettings();

        var sparkle = ModIcon.FromGeometry(SparkleSvg);

        context.ThemeChanged += OnThemeChanged;

        // 1. Вкладка между существующими разделами: сразу после «Маршрутов» (перед «TG Proxy»).
        context.RegisterTab(new ModTab(
            Id: "overview",
            Title: "Пример мода",
            Glyph: "\uE734",
            CreateView: CreateMainView)
        {
            Icon = sparkle,
            Placement = new ModTabPlacement(AnchorSection: "routes", Position: ModTabPosition.After),
            Tooltip = "Демонстрационная вкладка мода (вставлена после «Маршрутов»)",
        });

        if (_settings.ShowBadge)
            context.SetTabBadge("overview", shown: true);

        // 2. Компактная кнопка-действие прямо в боковом меню (после раздела «Моды»).
        context.RegisterRailButton(new ModRailButton(
            Id: "quick-ping",
            Title: "Счётчик +1",
            Icon: ModIcon.FromGlyph("\uE710"),
            OnClick: IncrementClicks,
            Placement: new ModTabPlacement(AnchorSection: "mods", Position: ModTabPosition.After),
            Tooltip: "Увеличить счётчик примера мода без переключения вкладки"));

        // 3. Плитка быстрого действия на «Главной».
        context.RegisterHomeAction(new ModHomeAction(
            Id: "open-sample",
            Title: "Пример мода",
            Note: "Открыть вкладку демонстрации API",
            Icon: sparkle,
            OnClick: () => context.OpenSection("mod:sample-mod:overview")));

        // 4. Пункт в контекстном меню значка в трее.
        context.RegisterTrayItem(new ModTrayItem(
            Id: "tray-open",
            Title: "Открыть «Пример мода»",
            OnClick: () => context.OpenSection("mod:sample-mod:overview"),
            Icon: sparkle));

        // 5. Задача в быстром поиске Ctrl+K.
        context.RegisterSearchTask(new ModSearchTask(
            Id: "reset-counter",
            Title: "Сбросить счётчик примера мода",
            Keywords: "пример мод счётчик сброс sample counter",
            OnSelect: ResetClicks,
            SectionLabel: "Пример мода",
            Icon: ModIcon.FromGlyph("\uE72C")));

        // 6. Собственная проверка в разделе «Диагностика».
        context.RegisterDoctorCheck("Пример мода", () =>
        [
            new ModDoctorItem($"Мод v{context.Mod.Version} активен (нажатий: {_settings.Clicks})", ModDoctorLevel.Ok),
            new ModDoctorItem($"Папка данных: {context.Mod.DataDirectory}", ModDoctorLevel.Ok),
        ]);

        // 7. Безопасный хук sing-box: только протоколирует сборку, ничего не ломая в маршрутах.
        context.RegisterSingBoxHook(hook =>
        {
            int outbounds = hook.Config["outbounds"] is JsonArray arr ? arr.Count : 0;
            hook.Log($"sing-box хук: режим {hook.Mode}, dnsOnly={hook.DnsOnly}, выходов={outbounds}");
        });

        context.Log($"инициализирован (хост NetZapret {context.HostVersion}, API v{context.ApiVersion})");
    }

    public void Shutdown()
    {
        if (_context is null)
            return;

        _context.ThemeChanged -= OnThemeChanged;
        _context.Log("остановлен");
        _greetingLabel = null;
        _themeLabel = null;
        _counterLabel = null;
    }

    // Часть мода, исполняемая внутри фонового процесса --supervisor (при runInSupervisor: true).
    public void ConfigureWinws(ISupervisorModContext context, WinwsHookContext winws)
    {
        context.Log($"winws2 хук: пресет «{winws.PresetName}», аргументов={winws.Arguments.Count}");
    }

    public FrameworkElement CreateSettingsView()
    {
        var panel = new StackPanel();

        var input = ModUi.TextBoxWithHint(
            initialText: _settings.Greeting,
            placeholder: "Текст приветствия на вкладке мода",
            clearable: true);
        input.Margin = new Thickness(0, 8, 0, 12);

        panel.Children.Add(new TextBlock
        {
            Text = "Текст приветствия на вкладке мода",
            FontWeight = FontWeights.SemiBold,
        });
        panel.Children.Add(input);

        panel.Children.Add(ModUi.RowLine());

        var status = ModUi.Caption(string.Empty);
        status.Margin = new Thickness(0, 10, 0, 0);
        status.Visibility = Visibility.Collapsed;

        void ShowStatus(string text)
        {
            status.Text = text;
            status.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        var badgeCtrl = ModUi.SwitchWithLabel(_settings.ShowBadge, value =>
        {
            _settings = _settings with { ShowBadge = value };
            SaveSettings(_settings);
            _context?.SetTabBadge("overview", value);
            ShowStatus(value ? "Индикатор на вкладке включён." : "Индикатор на вкладке скрыт.");
        }, out _, out _);

        panel.Children.Add(ModUi.Row(
            "Индикатор-точка на вкладке",
            badgeCtrl,
            subtitle: null,
            info: "Показывает цветную точку рядом с вкладкой мода в боковом меню."));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };

        var save = ModUi.PrimaryButton("Сохранить", () =>
        {
            var text = input.Text.Trim();
            _settings = _settings with { Greeting = string.IsNullOrEmpty(text) ? "Привет из мода!" : text };
            SaveSettings(_settings);
            if (_greetingLabel is { } greeting)
                greeting.Text = _settings.Greeting;
            ShowStatus("Настройки сохранены в папку data мода.");
        }, ModIcon.FromGlyph("\uE74E"));
        save.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(save);

        var reset = ModUi.DangerButton("Сбросить счётчик", () =>
        {
            ResetClicks();
            ShowStatus("Счётчик обнулён.");
        }, ModIcon.FromGlyph("\uE72C"));
        buttons.Children.Add(reset);

        panel.Children.Add(buttons);
        panel.Children.Add(status);
        return panel;
    }

    private FrameworkElement CreateMainView()
    {
        var root = new StackPanel();

        var header = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 16) };
        header.Children.Add(ModUi.Title(_context?.Mod.Name ?? "Пример мода"));
        header.Children.Add(ModUi.Info(
            $"Версия {_context?.Mod.Version} · NetZapret {_context?.HostVersion} · API v{_context?.ApiVersion ?? 1}.\n" +
            "Демонстрирует вкладку, кнопку меню, плитку «Главной», пункт трея, поиск Ctrl+K, проверку в «Диагностике» и хуки движков."));

        var badge = ModUi.Badge("API v" + (_context?.ApiVersion ?? 1), ModBadgeTone.Neutral);
        badge.Margin = new Thickness(12, 0, 0, 0);
        header.Children.Add(badge);
        root.Children.Add(header);

        var body = new StackPanel();
        var greetingLabel = new TextBlock
        {
            Text = _settings.Greeting,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        body.Children.Add(greetingLabel);

        var counterLabel = ModUi.Caption(CounterText());
        counterLabel.Margin = new Thickness(0, 8, 0, 0);
        body.Children.Add(counterLabel);

        var themeLabel = ModUi.Caption(ThemeStatusText());
        themeLabel.Margin = new Thickness(0, 4, 0, 14);
        body.Children.Add(themeLabel);

        var actions = new WrapPanel { Orientation = Orientation.Horizontal };

        var increment = ModUi.PrimaryButton("Увеличить счётчик", IncrementClicks, ModIcon.FromGlyph("\uE710"));
        increment.Margin = new Thickness(0, 0, 8, 8);
        actions.Children.Add(increment);

        var toggleBadge = ModUi.GhostButton("Переключить точку на вкладке", () =>
        {
            _settings = _settings with { ShowBadge = !_settings.ShowBadge };
            SaveSettings(_settings);
            _context?.SetTabBadge("overview", _settings.ShowBadge);
        }, ModIcon.FromGlyph("\uEA8F"));
        toggleBadge.Margin = new Thickness(0, 0, 8, 8);
        actions.Children.Add(toggleBadge);

        var openMods = ModUi.GhostButton("Открыть «Моды»", () => _context?.OpenSection("mods"), ModIcon.FromGlyph("\uEA86"));
        openMods.Margin = new Thickness(0, 0, 8, 8);
        actions.Children.Add(openMods);

        var resetIcon = ModUi.IconButton(ModIcon.FromGlyph("\uE72C"), ResetClicks, "Сбросить счётчик");
        resetIcon.Margin = new Thickness(0, 0, 0, 8);
        actions.Children.Add(resetIcon);

        body.Children.Add(actions);

        root.Loaded += (_, _) =>
        {
            _greetingLabel = greetingLabel;
            _counterLabel = counterLabel;
            _themeLabel = themeLabel;
            greetingLabel.Text = _settings.Greeting;
        };
        root.Unloaded += (_, _) =>
        {
            if (ReferenceEquals(_greetingLabel, greetingLabel))
                _greetingLabel = null;
            if (ReferenceEquals(_counterLabel, counterLabel))
                _counterLabel = null;
            if (ReferenceEquals(_themeLabel, themeLabel))
                _themeLabel = null;
        };

        root.Children.Add(ModUi.Card(body));
        return ModUi.PageScroll(root);
    }

    private void IncrementClicks()
    {
        _settings = _settings with { Clicks = _settings.Clicks + 1 };
        SaveSettings(_settings);

        if (_counterLabel is { } label)
            label.Text = CounterText();

        _context?.Log($"счётчик увеличен до {_settings.Clicks}");
    }

    private void ResetClicks()
    {
        _settings = _settings with { Clicks = 0 };
        SaveSettings(_settings);

        if (_counterLabel is { } label)
            label.Text = CounterText();

        _context?.Log("счётчик обнулён");
    }

    private void OnThemeChanged()
    {
        if (_themeLabel is { } label && label.Dispatcher.CheckAccess() && label.IsLoaded)
            label.Text = ThemeStatusText();
    }

    private string CounterText() => $"Нажатий сохранено в data\\settings.json: {_settings.Clicks}";

    private string ThemeStatusText() =>
        $"Текущая палитра окна: {(_context?.IsDarkTheme == true ? "тёмная" : "светлая")}";

    private string SettingsPath =>
        Path.Combine(_context?.Mod.DataDirectory ?? ".", "settings.json");

    private SampleModSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<SampleModSettings>(File.ReadAllText(SettingsPath, Encoding.UTF8)) ?? new();
        }
        catch (Exception)
        {
            // При ошибке чтения используем значения по умолчанию.
        }

        return new SampleModSettings();
    }

    private void SaveSettings(SampleModSettings settings)
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsPath);

            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex)
        {
            _context?.Log("не удалось сохранить настройки: " + ex.Message);
        }
    }
}

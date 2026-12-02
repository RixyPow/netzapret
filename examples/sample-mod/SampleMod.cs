using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using NetZapret.ModApi;

namespace SampleMod;

/// <summary>Личные настройки мода, сохраняемые в <c>mods\sample-mod\data\settings.json</c>.</summary>
internal sealed record SampleModSettings
{
    public string Greeting { get; init; } = "Привет из стороннего мода NetZapret!";

    public int Clicks { get; init; }
}

/// <summary>
/// Образец мода для NetZapret: добавляет свою вкладку в боковое меню
/// и страницу настроек, автоматически подстраивается под тему окна.
/// </summary>
public sealed class SampleModEntry : IMod
{
    private IModContext? _context;
    private SampleModSettings _settings = new();
    private TextBlock? _themeLabel;

    public void Initialize(IModContext context)
    {
        _context = context;
        _settings = LoadSettings();

        context.ThemeChanged += OnThemeChanged;
        context.RegisterTab(new ModTab(
            Id: "overview",
            Title: "Пример мода",
            Glyph: "\uE734",
            CreateView: CreateMainView));

        context.Log($"инициализирован (хост NetZapret {context.HostVersion}, API v{context.ApiVersion})");
    }

    public void Shutdown()
    {
        if (_context is null)
            return;

        _context.ThemeChanged -= OnThemeChanged;
        _context.Log("остановлен");
        _themeLabel = null;
    }

    public FrameworkElement CreateSettingsView()
    {
        var panel = new StackPanel();

        var label = new TextBlock
        {
            Text = "Текст приветствия на вкладке мода",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
        };
        panel.Children.Add(label);

        var input = new TextBox
        {
            Text = _settings.Greeting,
            Margin = new Thickness(0, 0, 0, 12),
        };
        panel.Children.Add(input);

        var status = new TextBlock { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        status.SetResourceReference(FrameworkElement.StyleProperty, "Caption");

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };

        var save = new Button
        {
            Content = "Сохранить",
            Padding = new Thickness(16, 8, 16, 8),
            Margin = new Thickness(0, 0, 8, 0),
        };
        save.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
        save.Click += (_, _) =>
        {
            var text = input.Text.Trim();
            _settings = _settings with { Greeting = string.IsNullOrEmpty(text) ? "Привет из мода!" : text };
            SaveSettings(_settings);
            status.Text = "Настройки сохранены в папку data мода.";
        };
        buttons.Children.Add(save);

        var reset = new Button
        {
            Content = "Сбросить счётчик",
            Padding = new Thickness(14, 8, 14, 8),
        };
        reset.SetResourceReference(FrameworkElement.StyleProperty, "Ghost");
        reset.Click += (_, _) =>
        {
            _settings = _settings with { Clicks = 0 };
            SaveSettings(_settings);
            status.Text = "Счётчик обнулён.";
        };
        buttons.Children.Add(reset);

        panel.Children.Add(buttons);
        panel.Children.Add(status);
        return panel;
    }

    private FrameworkElement CreateMainView()
    {
        var scroll = new ScrollViewer { Padding = new Thickness(32, 28, 32, 28) };
        scroll.SetResourceReference(FrameworkElement.StyleProperty, "PageScroll");
        scroll.SetResourceReference(Control.BackgroundProperty, "Chrome");

        var root = new StackPanel();

        var title = new TextBlock { Text = _context?.Mod.Name ?? "Пример мода" };
        title.SetResourceReference(FrameworkElement.StyleProperty, "Title");
        root.Children.Add(title);

        var subtitle = new TextBlock
        {
            Text = $"Версия {_context?.Mod.Version} · API v{_context?.ApiVersion} · NetZapret {_context?.HostVersion}",
            Margin = new Thickness(0, 6, 0, 18),
        };
        subtitle.SetResourceReference(FrameworkElement.StyleProperty, "Caption");
        root.Children.Add(subtitle);

        // Карточка в цветах активной темы NetZapret (Surface, CardEdge, Text, Accent).
        var card = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(2),
            Padding = new Thickness(18, 16, 18, 16),
        };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "CardEdge");

        var body = new StackPanel();

        var greeting = new TextBlock
        {
            Text = _settings.Greeting,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        body.Children.Add(greeting);

        var counter = new TextBlock
        {
            Text = $"Нажатий сохранено в data\\settings.json: {_settings.Clicks}",
            Margin = new Thickness(0, 8, 0, 0),
        };
        counter.SetResourceReference(FrameworkElement.StyleProperty, "Caption");
        body.Children.Add(counter);

        _themeLabel = new TextBlock
        {
            Text = ThemeStatusText(),
            Margin = new Thickness(0, 4, 0, 14),
        };
        _themeLabel.SetResourceReference(FrameworkElement.StyleProperty, "Caption");
        body.Children.Add(_themeLabel);

        var actions = new StackPanel { Orientation = Orientation.Horizontal };

        var increment = new Button
        {
            Content = "Увеличить счётчик",
            Padding = new Thickness(16, 8, 16, 8),
            Margin = new Thickness(0, 0, 8, 0),
        };
        increment.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
        increment.Click += (_, _) =>
        {
            _settings = _settings with { Clicks = _settings.Clicks + 1 };
            SaveSettings(_settings);
            counter.Text = $"Нажатий сохранено в data\\settings.json: {_settings.Clicks}";
            _context?.Log($"счётчик увеличен до {_settings.Clicks}");
        };
        actions.Children.Add(increment);

        var openMods = new Button
        {
            Content = "Вернуться в «Моды»",
            Padding = new Thickness(14, 8, 14, 8),
        };
        openMods.SetResourceReference(FrameworkElement.StyleProperty, "Ghost");
        openMods.Click += (_, _) => _context?.OpenSection("mods");
        actions.Children.Add(openMods);

        body.Children.Add(actions);
        card.Child = body;
        root.Children.Add(card);

        scroll.Content = root;
        return scroll;
    }

    private void OnThemeChanged()
    {
        if (_themeLabel is { } label)
            label.Text = ThemeStatusText();
    }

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

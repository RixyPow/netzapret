using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using NetZapret.Subscriptions;

namespace NetZapret.Gui.Views;

/// <summary>
/// Правка подписки: имя и замена ссылки либо файла локальной подписки.
/// </summary>
/// <remarks>
/// Отказ — «Отмена» и крестик: ничего не меняется.
/// </remarks>
public partial class SubscriptionEditWindow : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    private readonly IReadOnlyCollection<string> _taken;
    private readonly bool _isLocal;
    private readonly string? _initialPreset;
    private readonly string? _initialCustomUa;

    /// <summary>Новое имя; <c>null</c> — отказались.</summary>
    public string? ChosenName { get; private set; }

    /// <summary>Новая ссылка; <c>null</c> — оставить прежнюю.</summary>
    public string? ChosenUrl { get; private set; }

    /// <summary>Новое тело локальной подписки; <c>null</c> — оставить прежнее.</summary>
    public string? ChosenBody { get; private set; }

    /// <summary>Выбранный пресет User-Agent (<c>null</c> — «Авто»).</summary>
    public string? ChosenUserAgentPreset { get; private set; }

    /// <summary>Выбранный свой User-Agent (только для пресета <c>custom</c>).</summary>
    public string? ChosenCustomUserAgent { get; private set; }

    /// <summary>Изменился ли User-Agent по сравнению с исходными настройками подписки.</summary>
    public bool UserAgentChanged { get; private set; }

    /// <param name="taken">Имена других подписок: два одинаковых имени не различить в меню и в метках пула.</param>
    /// <param name="isLocal">Локальная подписка из файла: вместо ссылки предлагается выбрать новый файл.</param>
    /// <param name="userAgentPreset">Текущий пресет User-Agent подписки.</param>
    /// <param name="customUserAgent">Текущий пользовательский User-Agent подписки.</param>
    public SubscriptionEditWindow(
        string name,
        IReadOnlyCollection<string> taken,
        bool isLocal = false,
        string? userAgentPreset = null,
        string? customUserAgent = null)
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        _taken = taken;
        _isLocal = isLocal;
        _initialPreset = SubscriptionUserAgent.NormalizePresetId(userAgentPreset);
        _initialCustomUa = string.Equals(_initialPreset, SubscriptionUserAgent.Custom, StringComparison.OrdinalIgnoreCase)
            ? SubscriptionUserAgent.SanitizeHeaderValue(customUserAgent)
            : null;
        if (string.IsNullOrEmpty(_initialCustomUa))
            _initialCustomUa = null;

        NameBox.Text = name;

        int selectedIdx = 0;
        for (int i = 0; i < SubscriptionUserAgent.All.Count; i++)
        {
            var preset = SubscriptionUserAgent.All[i];
            UserAgentBox.Items.Add(preset.Label);
            if (_initialPreset is not null
                && preset.Id.Equals(_initialPreset, StringComparison.OrdinalIgnoreCase))
            {
                selectedIdx = i;
            }
        }

        UserAgentBox.SelectedIndex = selectedIdx;
        CustomUserAgentBox.Text = _initialCustomUa ?? string.Empty;
        CustomUserAgentSection.Visibility = SubscriptionUserAgent.All[selectedIdx].IsCustom
            ? Visibility.Visible
            : Visibility.Collapsed;

        SecretPasteGuard.Attach(UrlBox, pasted =>
        {
            // Если вставили YAML mihomo с одной ссылкой в proxy-providers — сразу подставим её.
            var found = KeyImport.FromText(pasted);
            if (found.SubscriptionUrl is { } url && url.Length <= SecretPasteGuard.SafePasswordBoxLimit)
            {
                UrlBox.Password = url;
                Problem.Visibility = Visibility.Collapsed;
                return;
            }

            Say("Вставлен многострочный текст или файл, а не одна ссылка. Если это файл подписки или список ключей — добавьте его через «+».");
        });

        if (isLocal)
        {
            UrlSection.Visibility = Visibility.Collapsed;
            FileSection.Visibility = Visibility.Visible;
        }

        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    private void OnPickFile(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Новый файл подписки",
            Filter = "Файлы подписок|*.yaml;*.yml;*.json;*.txt|Все файлы|*.*",
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            if (new FileInfo(dialog.FileName).Length > LocalSubscriptions.MaxFileBytes)
            {
                Say("Файл слишком большой для подписки.");
                return;
            }

            var text = File.ReadAllText(dialog.FileName);
            var (servers, errors) = SubscriptionParser.ParseBody(text);

            if (servers.Count == 0)
            {
                Say("Файл не разбирается: " + (errors.FirstOrDefault() ?? "серверов нет") + ".");
                return;
            }

            ChosenBody = text;
            Problem.Visibility = Visibility.Collapsed;
            FilePicked.Text = $"Выбран файл «{Path.GetFileName(dialog.FileName)}»: серверов {servers.Count}. Нажмите «Сохранить».";
            FilePicked.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            Say("Файл не читается: " + ex.GetBaseException().Message);
        }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();

        if (name.Length == 0)
        {
            Say("Имя не может быть пустым.");
            return;
        }

        if (_taken.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            Say($"Подписка «{name}» уже есть. Дайте другое имя.");
            return;
        }

        if (!_isLocal)
        {
            var raw = UrlBox.Password.Trim();

            if (raw.Length > 0)
            {
                if (SubscriptionClient.IsEncryptedHapp(raw))
                {
                    Say(SubscriptionClient.EncryptedHappMessage);
                    return;
                }

                // Та же проверка, что при добавлении: обёртки клиентов разворачиваются.
                if (!SubscriptionClient.TryUnwrap(raw, out var unwrapped) || unwrapped is null)
                {
                    Say("Это не похоже на ссылку подписки: нужна http, https либо обёртка happ, kabosu, clash, v2raytun или sn.");
                    return;
                }

                ChosenUrl = unwrapped.AbsoluteUri;
            }

            int idx = Math.Clamp(UserAgentBox.SelectedIndex, 0, SubscriptionUserAgent.All.Count - 1);
            var preset = SubscriptionUserAgent.All[idx];
            var normalizedPreset = SubscriptionUserAgent.NormalizePresetId(preset.Id);
            string? normalizedCustom = null;

            if (preset.IsCustom)
            {
                normalizedCustom = SubscriptionUserAgent.SanitizeHeaderValue(CustomUserAgentBox.Text);
                if (string.IsNullOrEmpty(normalizedCustom))
                {
                    Say("Укажите свой User-Agent или выберите один из пресетов.");
                    return;
                }
            }

            ChosenUserAgentPreset = normalizedPreset;
            ChosenCustomUserAgent = normalizedCustom;
            UserAgentChanged = !string.Equals(_initialPreset, normalizedPreset, StringComparison.Ordinal)
                || !string.Equals(_initialCustomUa, normalizedCustom, StringComparison.Ordinal);
        }

        ChosenName = name;
        DialogResult = true;
    }

    private void OnUserAgentChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CustomUserAgentSection is null || UserAgentBox is null)
            return;

        int idx = UserAgentBox.SelectedIndex;
        bool isCustom = idx >= 0 && idx < SubscriptionUserAgent.All.Count && SubscriptionUserAgent.All[idx].IsCustom;
        CustomUserAgentSection.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Say(string text)
    {
        Problem.Text = text;
        Problem.Visibility = Visibility.Visible;
    }
}

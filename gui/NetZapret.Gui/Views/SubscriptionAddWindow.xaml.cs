using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NetZapret.Subscriptions;

namespace NetZapret.Gui.Views;

/// <summary>Что добавлять: подписку по ссылке, локальный файл подписки, несколько ссылок из конфига или ключи.</summary>
public enum AddKind
{
    Subscription,
    Keys,
    LocalSubscription,
    MultipleSubscriptions,
}

/// <summary>Выбор в окне добавления.</summary>
/// <param name="Name">Имя подписки; <c>null</c> — придумать. У ключей не бывает.</param>
/// <param name="Input">Ссылка подписки (обёртки развёрнуты), тело локальной подписки либо ключи строками.</param>
/// <param name="InPool">Сразу в работу.</param>
/// <param name="ExtraSubscriptions">Дополнительные ссылки подписок из <c>proxy-providers:</c> конфига mihomo.</param>
public sealed record AddRequest(
    AddKind Kind,
    string? Name,
    string Input,
    bool InPool,
    IReadOnlyList<MihomoProxyProvider>? ExtraSubscriptions = null,
    string? UserAgentPreset = null,
    string? CustomUserAgent = null);

/// <summary>
/// Добавление подписки или ключей — отдельным окном, как в Happ.
/// </summary>
/// <remarks>
/// <para>
/// Владелец 01.10: «сделаем добавление подписки отдельным окном, где всё
/// красиво скомпонуем, как в Happ, а «из файла» и «из буфера» — двумя
/// кнопками сверху». До того это была карточка на вкладке с одним полем
/// на всё.
/// </para>
/// <para>
/// Окно только собирает и проверяет. Добавляет вкладка — тем же кодом,
/// что и прежде, — а окно лишь не отпускает того, что не добавится:
/// ошибка видна здесь же, пока человек ещё может её поправить.
/// </para>
/// </remarks>
public partial class SubscriptionAddWindow : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    private readonly IReadOnlyCollection<string> _taken;

    /// <summary>Что выбрано; <c>null</c> — отказались.</summary>
    public AddRequest? Request { get; private set; }

    /// <param name="taken">Имена подписок: двух одинаковых не различить в меню и в метках пула.</param>
    /// <param name="pasteOnOpen">Ctrl+V на вкладке: сразу взять из буфера.</param>
    public SubscriptionAddWindow(IReadOnlyCollection<string> taken, bool pasteOnOpen = false)
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        _taken = taken;

        foreach (var preset in SubscriptionUserAgent.All)
            UserAgentBox.Items.Add(preset.Label);
        UserAgentBox.SelectedIndex = 0;

        SecretPasteGuard.Attach(UrlBox, pasted => Fill(pasted, name: null, where: "Вставлено"));
        SecretPasteGuard.Attach(KeysBox, OnOversizedKeysPaste);
        UrlBox.PasswordChanged += OnUrlPasswordChanged;
        KeysBox.PasswordChanged += OnKeysPasswordChanged;

        Loaded += (_, _) =>
        {
            if (pasteOnOpen)
                FromClipboard();
            else
                UrlBox.Focus();
        };

        Closed += (_, _) =>
        {
            CancelSafely(Interlocked.Exchange(ref _lookup, null));
            _largeKeys = null;
            _localBody = null;
            _extraSubscriptions = null;
            _lastImportError = null;
        };
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private bool KeysChosen => KindBox.SelectedIndex == 1;

    private void OnKind(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        // Вызывается и при разборе разметки, раньше, чем поля созданы.
        if (SubscriptionFields is null || KeyFields is null)
            return;

        SubscriptionFields.Visibility = KeysChosen ? Visibility.Collapsed : Visibility.Visible;
        KeyFields.Visibility = KeysChosen ? Visibility.Visible : Visibility.Collapsed;
        _lastImportError = null;
        Problem.Visibility = Visibility.Collapsed;
    }

    private void OnInPool(object sender, RoutedEventArgs e) =>
        InPoolWord.Text = InPool.IsChecked == true ? "вкл." : "выкл.";

    private void OnUserAgentChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CustomUserAgentSection is null || UserAgentBox is null)
            return;

        var preset = SelectedUserAgentPreset();
        CustomUserAgentSection.Visibility = preset.IsCustom ? Visibility.Visible : Visibility.Collapsed;
        _askedUrl = null;
    }

    private SubscriptionUserAgentPreset SelectedUserAgentPreset()
    {
        int idx = UserAgentBox?.SelectedIndex ?? 0;
        if (idx < 0 || idx >= SubscriptionUserAgent.All.Count)
            return SubscriptionUserAgent.All[0];

        return SubscriptionUserAgent.All[idx];
    }

    private SubscriptionFetchProfile? SelectedFetchProfile()
    {
        var preset = SelectedUserAgentPreset();
        var presetId = SubscriptionUserAgent.NormalizePresetId(preset.Id);
        if (presetId is null)
            return null;

        var custom = preset.IsCustom ? SubscriptionUserAgent.SanitizeHeaderValue(CustomUserAgentBox?.Text) : null;
        return preset.IsCustom && string.IsNullOrEmpty(custom)
            ? null
            : new SubscriptionFetchProfile(presetId, custom);
    }

    private void OnFromClipboard(object sender, RoutedEventArgs e) => FromClipboard();

    private void FromClipboard()
    {
        string? text;

        try
        {
            if (Clipboard.ContainsText())
            {
                text = Clipboard.GetText();
            }
            else if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } image)
            {
                text = ReadQr(image);

                if (text is null)
                {
                    Say("В буфере картинка, но QR-кода на ней не нашлось.");
                    return;
                }
            }
            else if (Clipboard.ContainsFileDropList() && Clipboard.GetFileDropList() is { Count: > 0 } files)
            {
                FromFile(files[0]!);
                return;
            }
            else
            {
                Say("В буфере ничего: скопируйте ключ, ссылку подписки или картинку с QR-кодом.");
                return;
            }
        }
        catch (Exception ex)
        {
            Say("Буфер не читается: " + ex.GetBaseException().Message);
            return;
        }

        Fill(text, name: null, where: "В буфере");
    }

    private void OnFromFile(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Подписка или ключ из файла",
            Filter = "Подписка, ключ или QR-код|*.yaml;*.yml;*.json;*.conf;*.txt;*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|"
                + "Файлы подписок|*.yaml;*.yml;*.json;*.txt|"
                + "Ключи и QR-коды|*.conf;*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|"
                + "Все файлы|*.*",
        };

        if (dialog.ShowDialog(this) == true)
            FromFile(dialog.FileName);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)
            && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 })
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.None;
    }

    private void OnDropFile(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)
            && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            e.Handled = true;
            FromFile(files[0]);
        }
    }

    private static readonly HashSet<string> ImportFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".yaml", ".yml", ".json", ".conf", ".txt", ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp",
    };

    /// <summary>
    /// Если пользователь вставил из буфера путь к локальному файлу подписки
    /// (например, через «Копировать путь» в Проводнике), открываем этот файл напрямую.
    /// </summary>
    private static string? TryLocalFilePath(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim();
        if (trimmed.IndexOfAny(['\r', '\n']) >= 0 || trimmed.Length > 512)
            return null;

        if (trimmed.Length >= 2 && ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\'')))
            trimmed = trimmed[1..^1].Trim();

        if (!Path.IsPathRooted(trimmed) || !ImportFileExtensions.Contains(Path.GetExtension(trimmed)))
            return null;

        return File.Exists(trimmed) ? trimmed : null;
    }

    private void FromFile(string path)
    {
        try
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();

            if (extension is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp")
            {
                // Декодируем из MemoryStream, чтобы не удерживать файловый дескриптор
                // и не дергать COM-проверку зоны безопасности UriSource.
                var bytes = File.ReadAllBytes(path);
                using var stream = new MemoryStream(bytes, writable: false);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();

                var text = ReadQr(image);

                if (text is null)
                {
                    SayImportError("На картинке QR-кода не нашлось.");
                    return;
                }

                Fill(text, name: null, where: "В QR-коде");
                return;
            }

            // Файл подписки или ключ — килобайты, редко до нескольких мегабайт.
            if (new FileInfo(path).Length > LocalSubscriptions.MaxFileBytes)
            {
                SayImportError("Файл слишком большой для подписки или ключа.");
                return;
            }

            Fill(File.ReadAllText(path), Path.GetFileNameWithoutExtension(path), "В файле");
        }
        catch (Exception ex)
        {
            SayImportError("Файл не читается: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>Тело локальной подписки из файла или буфера (mihomo YAML, Xray JSON, base64).</summary>
    private string? _localBody;

    /// <summary>Ссылки подписок из <c>proxy-providers:</c> конфига mihomo.</summary>
    private IReadOnlyList<MihomoProxyProvider>? _extraSubscriptions;

    /// <summary>
    /// Причина последней неудачи импорта из файла или буфера: сохраняем, чтобы
    /// последующее нажатие «Добавить» при пустом поле ссылки не затирало её общей ошибкой про URL.
    /// </summary>
    private string? _lastImportError;

    /// <summary>
    /// Большой список ключей длиннее <see cref="SecretPasteGuard.SafePasswordBoxLimit"/>:
    /// хранится отдельно от <see cref="System.Windows.Controls.PasswordBox"/>, чтобы не упереться
    /// в предел 65 536 символов у <see cref="System.Security.SecureString"/> (NZ-FB8EB5).
    /// </summary>
    private string? _largeKeys;
    private bool _suppressKeysChanged;

    private void SetLocalOrMultiState(string? body, IReadOnlyList<MihomoProxyProvider>? extraSubscriptions)
    {
        _localBody = body;
        _extraSubscriptions = extraSubscriptions;
        bool hideUrl = body is not null || (extraSubscriptions is { Count: > 1 });
        UrlSection.Visibility = hideUrl ? Visibility.Collapsed : Visibility.Visible;
        LocalSection.Visibility = hideUrl ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnUrlPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (UrlBox.Password.Length > 0)
            _lastImportError = null;
    }

    private void SetLargeKeys(string? keys)
    {
        _largeKeys = keys;
        if (keys is not null)
        {
            _suppressKeysChanged = true;
            try
            {
                KeysBox.Password = string.Empty;
            }
            finally
            {
                _suppressKeysChanged = false;
            }
        }
    }

    private void OnKeysPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_suppressKeysChanged && KeysBox.Password.Length > 0)
        {
            _largeKeys = null;
            _lastImportError = null;
        }
    }

    private void OnOversizedKeysPaste(string pasted)
    {
        var existing = _largeKeys ?? KeysBox.Password;
        var combined = string.IsNullOrWhiteSpace(existing) ? pasted : existing + "\n" + pasted;
        Fill(combined, name: null, where: "Вставлено");
    }

    private void OnUseUrlInstead(object sender, RoutedEventArgs e)
    {
        SetLocalOrMultiState(null, null);
        _lastImportError = null;
        Found.Visibility = Visibility.Collapsed;
        UrlBox.Focus();
    }

    /// <summary>
    /// Найденное — в поля, тип — по найденному. Добавляет только «Добавить».
    /// </summary>
    /// <remarks>
    /// Не добавлять сразу — нарочно: у подписки ещё нет имени, а человек
    /// мог взять не то из буфера. Найденное названо словами, но не показано:
    /// ключ и ссылка равносильны паролю.
    /// </remarks>
    private void Fill(string? text, string? name, string where)
    {
        if (where != "В файле" && TryLocalFilePath(text) is { } filePath)
        {
            FromFile(filePath);
            return;
        }

        var found = KeyImport.FromText(text, name);

        if (found.SubscriptionBody is { } body)
        {
            _lookup?.Cancel();
            _lastImportError = null;
            SetLargeKeys(null);
            KindBox.SelectedIndex = 0;
            UrlBox.Password = string.Empty;
            SetLocalOrMultiState(body, found.SubscriptionUrls);

            var current = NameBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(name) && (current.Length == 0 || current == _autoName))
            {
                _autoName = Unique(name.Trim());
                NameBox.Text = _autoName;
            }

            var label = found.SubscriptionFormat is { } fmt ? $"подписка ({fmt})" : "подписка";
            var count = Count(found.ServerCount, "сервер", "сервера", "серверов");
            var extra = found.UsableCount < found.ServerCount
                ? $" (sing-box поддерживает {found.UsableCount})"
                : string.Empty;
            var providersNote = found.SubscriptionUrls is { Count: > 0 } providers
                ? $" и {Count(providers.Count, "ссылка", "ссылки", "ссылок")} из proxy-providers"
                : string.Empty;

            Show($"{where}: {label}, {count}{extra}{providersNote}. Нажмите «Добавить».");
            return;
        }

        if (found.Keys.Count > 0)
        {
            _lastImportError = null;
            SetLocalOrMultiState(null, null);
            KindBox.SelectedIndex = 1;
            var joined = string.Join("\n", found.Keys);
            if (joined.Length > SecretPasteGuard.SafePasswordBoxLimit)
            {
                SetLargeKeys(joined);
            }
            else
            {
                SetLargeKeys(null);
                KeysBox.Password = joined;
            }

            Show($"{where}: {Count(found.Keys.Count, "ключ", "ключа", "ключей")}. "
                + (found.Note is { } note ? char.ToUpperInvariant(note[0]) + note[1..] + ". " : string.Empty)
                + "Нажмите «Добавить».");
            return;
        }

        if (found.SubscriptionUrl is { } url)
        {
            if (url.Length > SecretPasteGuard.SafePasswordBoxLimit)
            {
                SayImportError("Ссылка подписки слишком длинная.");
                return;
            }

            _lastImportError = null;
            SetLargeKeys(null);
            SetLocalOrMultiState(null, null);
            KindBox.SelectedIndex = 0;
            UrlBox.Password = url;

            var preferredName = !string.IsNullOrWhiteSpace(found.Note) ? found.Note : name;
            var current = NameBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(preferredName) && (current.Length == 0 || current == _autoName))
            {
                _autoName = Unique(preferredName.Trim());
                NameBox.Text = _autoName;
            }

            var sourceLabel = found.SubscriptionFormat is { } fmt ? $"ссылка подписки из {fmt}" : "ссылка подписки";
            Show($"{where}: {sourceLabel}. Спрашиваю у панели название…");
            _ = LookupAsync(url);
            return;
        }

        if (found.SubscriptionUrls is { Count: > 1 } multiple)
        {
            _lookup?.Cancel();
            _lastImportError = null;
            SetLargeKeys(null);
            KindBox.SelectedIndex = 0;
            UrlBox.Password = string.Empty;
            SetLocalOrMultiState(null, multiple);

            var previewNames = string.Join(", ", multiple.Take(4).Select(p => p.Name));
            if (multiple.Count > 4)
                previewNames += "…";

            var fmt = found.SubscriptionFormat ?? "конфиг";
            Show($"{where}: {fmt} — найдено {Count(multiple.Count, "подписка", "подписки", "подписок")} ({previewNames}). Нажмите «Добавить».");
            return;
        }

        SayImportError($"{where} {found.Problem}.");
    }

    /// <summary>Ссылка, о которой уже спрашивали, — чтобы не спрашивать дважды.</summary>
    private string? _askedUrl;

    /// <summary>Имя, подставленное по ответу панели: его можно заменить, а вписанное руками — нет.</summary>
    private string? _autoName;

    private CancellationTokenSource? _lookup;

    /// <summary>Ссылку вписали руками — спросить панель, как и о найденной в буфере.</summary>
    private void OnUrlLeft(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (KeyImport.FromText(UrlBox.Password).SubscriptionUrl is { } url && url != _askedUrl)
            _ = LookupAsync(url);
    }

    /// <summary>
    /// Спрашивает панель о подписке: название — в имя, число серверов — в строку.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Владелец 01.10: «из буфера не может автоматически взять название
    /// подписки?» Может: панели присылают его заголовком profile-title,
    /// и программа его уже читает (SubscriptionInfo.Title) — для окна
    /// добавления его просто не спрашивали.
    /// </para>
    /// <para>
    /// Имя ставится, только если человек не вписал своё. Отказ панели — не
    /// запрет добавить: панели лежат минутами, а программа у добавленной
    /// подписки переспросит сама. Чтение ничего не пишет на диск, так что
    /// «Отмена» не оставляет ответа панели — а в нём ключи.
    /// </para>
    /// </remarks>
    private async Task LookupAsync(string url)
    {
        using var cancel = new CancellationTokenSource();
        CancelSafely(Interlocked.Exchange(ref _lookup, cancel));
        var token = cancel.Token;
        _askedUrl = url;

        try
        {
            using var client = SubscriptionClient.Create(SelectedFetchProfile());
            var info = await client.FetchAsync(new Uri(url), token);

            if (token.IsCancellationRequested || !IsLoaded)
                return;

            var title = info.Title?.Trim();
            var current = NameBox.Text.Trim();

            if (!string.IsNullOrEmpty(title) && (current.Length == 0 || current == _autoName))
            {
                _autoName = Unique(title);
                NameBox.Text = _autoName;
            }

            int usable = info.Servers.Count(s => s.IsUsableOutbound);

            Show((string.IsNullOrEmpty(title) ? "Подписка отвечает" : $"Подписка «{title}»")
                + $": серверов {usable}. Нажмите «Добавить».");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Спросили о другой ссылке или закрыли окно — ответ уже не нужен.
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && IsLoaded)
                Say("Панель не ответила: " + PanelError.Describe(ex) + ". Добавить всё равно можно — программа переспросит сама.");
        }
        finally
        {
            Interlocked.CompareExchange(ref _lookup, null, cancel);
        }
    }

    /// <summary>Название панели, если оно ещё не занято; иначе с номером.</summary>
    private string Unique(string title)
    {
        if (!_taken.Contains(title, StringComparer.OrdinalIgnoreCase))
            return title;

        for (int n = 2; ; n++)
        {
            var candidate = $"{title} {n}";

            if (!_taken.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                return candidate;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        CancelSafely(Interlocked.Exchange(ref _lookup, null));
        base.OnClosed(e);
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        bool inPool = InPool.IsChecked == true;

        if (!KeysChosen && _localBody is { } localBody)
        {
            var localName = NameBox.Text.Trim();

            if (localName.Length > 0 && _taken.Contains(localName, StringComparer.OrdinalIgnoreCase))
            {
                Say($"Подписка «{localName}» уже есть. Дайте другое имя.");
                return;
            }

            Request = new AddRequest(AddKind.LocalSubscription, localName.Length == 0 ? null : localName, localBody, inPool, _extraSubscriptions);
            DialogResult = true;
            return;
        }

        if (!KeysChosen && _extraSubscriptions is { Count: > 1 } multi)
        {
            Request = new AddRequest(AddKind.MultipleSubscriptions, null, string.Empty, inPool, multi);
            DialogResult = true;
            return;
        }

        // Ключи, вставленные в поле ссылки, — тоже ключи: прежде одно поле
        // принимало и то и другое, и люди так и будут вставлять.
        var input = KeysChosen ? (_largeKeys ?? KeysBox.Password) : UrlBox.Password;
        if (string.IsNullOrWhiteSpace(input) && _lastImportError is { } savedError)
        {
            Say(savedError);
            return;
        }

        if (!KeysChosen && TryLocalFilePath(input) is { } filePath)
        {
            FromFile(filePath);
            return;
        }

        var found = KeyImport.FromText(input);

        if (found.SubscriptionBody is { } pastedBody)
        {
            var localName = NameBox.Text.Trim();

            if (localName.Length > 0 && _taken.Contains(localName, StringComparer.OrdinalIgnoreCase))
            {
                Say($"Подписка «{localName}» уже есть. Дайте другое имя.");
                return;
            }

            Request = new AddRequest(AddKind.LocalSubscription, localName.Length == 0 ? null : localName, pastedBody, inPool, found.SubscriptionUrls);
            DialogResult = true;
            return;
        }

        if (found.SubscriptionUrls is { Count: > 1 } pastedMulti)
        {
            Request = new AddRequest(AddKind.MultipleSubscriptions, null, string.Empty, inPool, pastedMulti);
            DialogResult = true;
            return;
        }

        if (found.Keys.Count > 0)
        {
            var (parsed, errors) = KeyRing.Parse(found.Keys);

            if (parsed.Count == 0)
            {
                Say("Ключ не разбирается: " + errors[0]);
                return;
            }

            Request = new AddRequest(AddKind.Keys, null, string.Join("\n", found.Keys), inPool);
            DialogResult = true;
            return;
        }

        // Ключ Amnezia узнан, но не разобран — причина его, а не общий список схем.
        if (AmneziaKey.Looks(input) && found.Problem is { } amnezia)
        {
            Say(char.ToUpperInvariant(amnezia[0]) + amnezia[1..] + ".");
            return;
        }

        if (KeysChosen)
        {
            Say("Ключей не нашлось: нужны строки вида vless://, trojan://, hysteria2://, tuic://, socks5://, "
                + "http://адрес:порт, wireguard://, vpn:// из AmneziaVPN и подобные.");
            return;
        }

        if (found.SubscriptionUrl is not { } url)
        {
            Say(SubscriptionClient.IsEncryptedHapp(input)
                ? SubscriptionClient.EncryptedHappMessage
                : "Это не похоже на ссылку подписки: нужна http, https либо обёртка happ, kabosu, clash, v2raytun или sn.");
            return;
        }

        var name = NameBox.Text.Trim();

        if (name.Length > 0 && _taken.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            Say($"Подписка «{name}» уже есть. Дайте другое имя.");
            return;
        }

        var uaPreset = SelectedUserAgentPreset();
        var normalizedPreset = SubscriptionUserAgent.NormalizePresetId(uaPreset.Id);
        string? normalizedCustom = null;

        if (uaPreset.IsCustom)
        {
            normalizedCustom = SubscriptionUserAgent.SanitizeHeaderValue(CustomUserAgentBox.Text);
            if (string.IsNullOrEmpty(normalizedCustom))
            {
                Say("Укажите свой User-Agent или выберите один из пресетов.");
                return;
            }
        }

        Request = new AddRequest(
            AddKind.Subscription,
            name.Length == 0 ? null : name,
            url,
            inPool,
            UserAgentPreset: normalizedPreset,
            CustomUserAgent: normalizedCustom);
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Show(string text)
    {
        Problem.Visibility = Visibility.Collapsed;
        Found.Text = text;
        Found.Visibility = Visibility.Visible;
    }

    private void SayImportError(string text)
    {
        _lastImportError = text;
        Say(text);
    }

    private void Say(string text)
    {
        Found.Visibility = Visibility.Collapsed;
        Problem.Text = text;
        Problem.Visibility = Visibility.Visible;
    }

    /// <summary>QR-код с картинки WPF: пиксели в BGRA — и в библиотеку.</summary>
    private static string? ReadQr(BitmapSource image)
    {
        var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        int stride = bgra.PixelWidth * 4;
        var pixels = new byte[stride * bgra.PixelHeight];

        bgra.CopyPixels(pixels, stride, 0);

        return KeyImport.ReadQr(pixels, bgra.PixelWidth, bgra.PixelHeight);
    }

    /// <summary>«1 ключ, 2 ключа, 5 ключей».</summary>
    private static string Count(int n, string one, string few, string many) =>
        Core.Ru.Count(n, one, few, many);
}

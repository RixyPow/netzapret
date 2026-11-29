using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace NetZapret.Desktop;

public sealed partial class ProfileView : UserControl
{
    private static readonly FilePickerFileType Profiles = new("Профиль NetZapret") { Patterns = ["*.nzprofile.json"] };
    private static readonly FilePickerFileType Yaml = new("Правила YAML") { Patterns = ["*.yaml", "*.yml"] };
    private static readonly FilePickerFileType VpnFiles = new("VPN-файлы") { Patterns = ["*.txt", "*.yaml", "*.yml", "*.json", "*.conf"] };
    private static readonly FilePickerFileType Json = new("Конфигурация JSON") { Patterns = ["*.json"] };
    private readonly ProfileEditorViewModel _model = new();

    internal CancellationToken Lifetime { get; set; }

    public ProfileView()
    {
        InitializeComponent();
        DataContext = _model;
    }

    private async void OpenProfile(object? sender, RoutedEventArgs args) =>
        await PickOpenAsync("Открыть профиль", Profiles, path =>
        {
            VpnSourceField.RevealPassword = false;
            return _model.OpenProfileAsync(path, Lifetime);
        });

    private async void SaveProfile(object? sender, RoutedEventArgs args) =>
        await PickSaveAsync("Сохранить профиль", "profile.nzprofile.json", "json", Profiles,
            path => _model.SaveProfileAsync(path, Lifetime));

    private async void ImportVpn(object? sender, RoutedEventArgs args) =>
        await PickOpenAsync("Загрузить VPN-файл", VpnFiles, path => _model.ImportVpnAsync(path, Lifetime));

    private void ClearVpn(object? sender, RoutedEventArgs args) => _model.ClearImportedVpn();

    private async void ImportRules(object? sender, RoutedEventArgs args) =>
        await PickOpenAsync("Загрузить маршруты", Yaml, path => _model.ImportRulesAsync(path, Lifetime));

    private async void CheckRules(object? sender, RoutedEventArgs args) => await _model.CheckRulesAsync(Lifetime);

    private async void ExportRules(object? sender, RoutedEventArgs args) =>
        await PickSaveAsync("Выгрузить маршруты", "rules.user.yaml", "yaml", Yaml,
            path => _model.ExportRulesAsync(path, Lifetime));

    private async void ExportLinux(object? sender, RoutedEventArgs args) =>
        await PickSaveAsync("Сохранить конфигурацию sing-box", "sing-box.json", "json", Json,
            path => _model.ExportLinuxAsync(path, Lifetime));

    private async Task PickOpenAsync(string title, FilePickerFileType type, Func<string, Task> use)
    {
        await PickAsync(async storage =>
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                FileTypeFilter = [type, FilePickerFileTypes.All],
            });
            return files.FirstOrDefault();
        }, use);
    }

    private Task PickSaveAsync(string title, string filename, string extension, FilePickerFileType type, Func<string, Task> use) =>
        PickAsync(storage => storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = filename,
            DefaultExtension = extension,
            ShowOverwritePrompt = true,
            FileTypeChoices = [type],
        }), use);

    private async Task PickAsync(Func<IStorageProvider, Task<IStorageFile?>> pick, Func<string, Task> use)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
            return;

        try
        {
            using var file = await pick(storage);
            if (file is null || Lifetime.IsCancellationRequested)
                return;

            if (file.TryGetLocalPath() is { } path)
                await use(path);
            else
                _model.ShowError("Выберите локальный файл.");
        }
        catch (Exception)
        {
            _model.ShowError("Не удалось открыть выбранный файл или диалог.");
        }
    }
}

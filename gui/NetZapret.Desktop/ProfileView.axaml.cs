using System.Net.NetworkInformation;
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

    internal ProfileEditorViewModel Model => _model;

    internal CancellationToken Lifetime { get; set; }

    public ProfileView()
    {
        InitializeComponent();
        DataContext = _model;
        if (OperatingSystem.IsLinux())
            Interfaces.ItemsSource = NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up
                    && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(adapter => adapter.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        else
            Interfaces.IsVisible = false;
    }

    internal void ShowSection(string section)
    {
        GeneralPanel.IsVisible = true;
        ExportManagedButton.IsVisible = true;
        VpnPanel.IsVisible = section == "vpn";
        DesyncPanel.IsVisible = section == "desync";
        RoutesPanel.IsVisible = section == "routes";
        DnsPanel.IsVisible = section == "dns";
    }

    internal void ShowSetupStep(int step)
    {
        GeneralPanel.IsVisible = step == 0;
        VpnPanel.IsVisible = step == 1 && _model.UsesVpn;
        DesyncPanel.IsVisible = step == 1 && _model.UsesDesync;
        RoutesPanel.IsVisible = step == 2;
        DnsPanel.IsVisible = step == 2 && _model.UsesVpn;
        ExportManagedButton.IsVisible = false;
        VpnSourceField.RevealPassword = false;
    }

    private void SelectInterface(object? sender, SelectionChangedEventArgs args)
    {
        if (Interfaces.SelectedItem is string name)
            _model.OutputInterface = name;
    }

    private async void ExportManagedLinux(object? sender, RoutedEventArgs args) =>
        await PickSaveAsync("Сохранить Linux-профиль", "profile.nzlinux.json", "json", Json,
            path => _model.ExportManagedLinuxAsync(path, Lifetime));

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

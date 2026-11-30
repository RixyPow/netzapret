using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using NetZapret.Core.Rules;

namespace NetZapret.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly CancellationTokenSource _closed = new();
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly WindowsEngineController? _windows;

    public MainWindow()
    {
        InitializeComponent();
        ProfileEditor.Lifetime = _closed.Token;
        SpeedPage.Lifetime = _closed.Token;
        Sidebar.SelectedIndex = 0;
        _refreshTimer.Tick += Refresh;
        Opened += Open;
        Closed += (_, _) =>
        {
            _refreshTimer.Stop();
            _closed.Cancel();
            try { TelegramPage.Close(); }
            finally { _closed.Dispose(); }
        };
    }

    internal MainWindow(IEngineController controller) : this()
    {
        _windows = controller as WindowsEngineController;
        OriginalButton.IsVisible = _windows is not null;
        WindowsModePanel.IsVisible = _windows is not null;
        DiagnosticsPage.Configure(controller, _windows?.Installation, _closed.Token);
        TelegramPage.Configure(_windows?.Installation, _closed.Token);
        DataContext = new DashboardViewModel(controller, _closed.Token);
    }

    private void Navigate(object? sender, SelectionChangedEventArgs args)
    {
        if (sender is not ListBox { SelectedItem: ListBoxItem { Tag: string section, Content: string title } })
            return;

        PageTitle.Text = title;
        HomePage.IsVisible = section == "home";
        ProfileEditor.IsVisible = section is "vpn" or "desync" or "routes" or "dns";
        DiagnosticsPage.IsVisible = section is "check" or "diagnostics";
        LookPage.IsVisible = section == "look";
        SpeedPage.IsVisible = section == "speed";
        TelegramPage.IsVisible = section == "telegram";
        ObservationPage.IsVisible = section == "observation";

        if (ObservationPage.IsVisible)
            ObservationPage.Refresh();

        if (ProfileEditor.IsVisible)
            ProfileEditor.ShowSection(section);

        if (section == "check")
            DiagnosticsPage.ShowCheck();
        else if (section == "diagnostics")
            DiagnosticsPage.ShowDiagnostics();

        Contents.Offset = default;
    }

    private void ChangeTheme(object? sender, RoutedEventArgs args) =>
        RequestedThemeVariant = UseLightTheme.IsChecked == true ? ThemeVariant.Light : ThemeVariant.Dark;

    private async void OpenOriginal(object? sender, RoutedEventArgs args)
    {
        if (_windows is null)
            return;

        try { await _windows.OpenOriginalAsync(_closed.Token); }
        catch (Exception) when (!_closed.IsCancellationRequested)
        {
            Sidebar.SelectedIndex = 0;
            (DataContext as DashboardViewModel)?.ReportActionError("Не удалось открыть классическое окно NetZapret.");
        }
        catch (OperationCanceledException) { }
    }

    private async void InstallService(object? sender, RoutedEventArgs args) => await PickSystemProfileAsync(update: false);

    private async void ApplyProfile(object? sender, RoutedEventArgs args) => await PickSystemProfileAsync(update: true);

    private async Task PickSystemProfileAsync(bool update)
    {
        if (DataContext is not DashboardViewModel model || !(update ? model.CanUpdateProfile : model.CanInstallService))
            return;

        _refreshTimer.Stop();

        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = update ? "Выбрать новый Linux-профиль" : "Выбрать профиль для установки службы",
                FileTypeFilter = [new FilePickerFileType("Профиль NetZapret или sing-box") { Patterns = ["*.json"] }],
            });
            using var file = files.FirstOrDefault();
            if (file is null || _closed.IsCancellationRequested)
                return;

            if (file.TryGetLocalPath() is not { } path)
                model.ReportActionError("Выберите локальный файл профиля.");
            else if (update)
                await model.UpdateProfileAsync(path);
            else
                await model.InstallServiceAsync(path);
        }
        catch (Exception)
        {
            model.ReportActionError("Не удалось открыть диалог профиля службы.");
        }
        finally
        {
            if (!_closed.IsCancellationRequested)
                _refreshTimer.Start();
        }
    }

    private async void SaveWindowsMode(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not DashboardViewModel model || WindowsMode.SelectedIndex < 0)
            return;

        var mode = WindowsMode.SelectedIndex switch
        {
            0 => OperatingMode.ProxyAll,
            1 => OperatingMode.DesyncOnly,
            _ => OperatingMode.Selective,
        };
        await model.SaveWindowsModeAsync(mode);
    }

    private async void Open(object? sender, EventArgs args)
    {
        _refreshTimer.Start();
        Refresh(sender, args);

        if (_windows is null)
            return;

        try
        {
            var mode = await _windows.ReadModeAsync(_closed.Token);
            WindowsMode.SelectedIndex = mode switch
            {
                OperatingMode.ProxyAll or OperatingMode.ProxyStrict => 0,
                OperatingMode.DesyncOnly => 1,
                OperatingMode.Selective => 2,
                _ => -1,
            };
        }
        catch (OperationCanceledException) { }
    }

    private async void Refresh(object? sender, EventArgs args)
    {
        TelegramPage.RefreshStatus();
        if (DataContext is DashboardViewModel model)
            await model.RefreshAsync();
    }
}

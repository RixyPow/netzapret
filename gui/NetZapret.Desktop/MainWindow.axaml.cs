using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace NetZapret.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly CancellationTokenSource _closed = new();
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    public MainWindow()
    {
        InitializeComponent();
        ProfileEditor.Lifetime = _closed.Token;
        _refreshTimer.Tick += Refresh;
        Opened += Open;
        Closed += (_, _) =>
        {
            _refreshTimer.Stop();
            _closed.Cancel();
            _closed.Dispose();
        };
    }

    internal MainWindow(IEngineController controller) : this()
    {
        DataContext = new DashboardViewModel(controller, _closed.Token);
    }

    private async void InstallService(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not DashboardViewModel { CanInstallService: true } model)
            return;

        _refreshTimer.Stop();

        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Выбрать экспортированный sing-box.json",
                FileTypeFilter = [new FilePickerFileType("Конфигурация sing-box") { Patterns = ["*.json"] }],
            });
            using var file = files.FirstOrDefault();
            if (file is null || _closed.IsCancellationRequested)
                return;

            if (file.TryGetLocalPath() is { } path)
                await model.InstallServiceAsync(path);
            else
                model.ReportActionError("Выберите локальный файл sing-box.json.");
        }
        catch (Exception)
        {
            model.ReportActionError("Не удалось открыть диалог установки службы.");
        }
        finally
        {
            if (!_closed.IsCancellationRequested)
                _refreshTimer.Start();
        }
    }

    private void Open(object? sender, EventArgs args)
    {
        _refreshTimer.Start();
        Refresh(sender, args);
    }

    private async void Refresh(object? sender, EventArgs args)
    {
        if (DataContext is DashboardViewModel model)
            await model.RefreshAsync();
    }
}

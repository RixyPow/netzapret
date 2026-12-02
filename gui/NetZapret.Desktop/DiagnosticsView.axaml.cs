using Avalonia.Controls;
using Avalonia.Interactivity;
using NetZapret.Core;

namespace NetZapret.Desktop;

public sealed partial class DiagnosticsView : UserControl
{
    private DiagnosticsViewModel _model = new();

    public DiagnosticsView()
    {
        InitializeComponent();
        DataContext = _model;
    }

    internal void Configure(IEngineController controller, string? windowsInstallation, CancellationToken lifetime)
    {
        if (OperatingSystem.IsWindows() && windowsInstallation is null)
            windowsInstallation = InstallRoot.Find(AppContext.BaseDirectory, AppContext.BaseDirectory);

        bool check = _model.IsCheck;
        _model.Cancel();
        _model = new DiagnosticsViewModel(controller, windowsInstallation, lifetime);
        _model.Select(check);
        DataContext = _model;
    }

    public void ShowCheck() => _model.Select(check: true);

    public void ShowDiagnostics() => _model.Select(check: false);

    private async void Run(object? sender, RoutedEventArgs args) => await _model.RunAsync();

    private void Cancel(object? sender, RoutedEventArgs args) => _model.Cancel();
}

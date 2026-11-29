using Avalonia.Controls;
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

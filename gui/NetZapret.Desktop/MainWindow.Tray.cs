using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace NetZapret.Desktop;

public sealed partial class MainWindow
{
    private bool _closeToTray;
    private bool _hasTray;
    private bool _exiting;
    private bool _exitRequested;

    internal void EnableTrayBehavior()
    {
        _closeToTray = true;
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Q && args.KeyModifiers == KeyModifiers.Control)
            {
                args.Handled = true;
                ExitFromMenu(this, args);
            }
        };
    }

    internal void SetTrayAvailable(bool available) => _hasTray = available;

    internal void RestoreFromTray()
    {
        if (_closed.IsCancellationRequested)
            return;

        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private bool MinimizeOnClose(WindowClosingEventArgs args)
    {
        if (!_closeToTray || _exitRequested || args.CloseReason is not
            (WindowCloseReason.Undefined or WindowCloseReason.WindowClosing))
            return false;

        args.Cancel = true;
        if (_hasTray)
            Hide();
        else
            WindowState = WindowState.Minimized;
        return true;
    }

    private async void ExitFromMenu(object? sender, RoutedEventArgs args) => await StopAndExitAsync();

    internal async Task StopAndExitAsync()
    {
        if (_exiting || DataContext is not DashboardViewModel dashboard)
            return;

        if (_applying)
        {
            RestoreFromTray();
            dashboard.ReportActionError("Дождитесь применения профиля и повторите выход.");
            return;
        }

        _exiting = true;
        _refreshTimer.Stop();
        try
        {
            if (await dashboard.StopForExitAsync())
            {
                _exitRequested = true;
                Close();
            }
            else
            {
                RestoreFromTray();
                Sidebar.SelectedIndex = 0;
            }
        }
        finally
        {
            _exiting = false;
            if (!_exitRequested && !_closed.IsCancellationRequested)
                _refreshTimer.Start();
        }
    }
}

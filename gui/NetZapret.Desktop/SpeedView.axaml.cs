using Avalonia.Controls;
using Avalonia.Interactivity;

namespace NetZapret.Desktop;

public sealed partial class SpeedView : UserControl
{
    private readonly SpeedViewModel _model = new();

    public SpeedView()
    {
        InitializeComponent();
        DataContext = _model;
    }

    internal CancellationToken Lifetime { set => _model.Lifetime = value; }

    private async void Start(object? sender, RoutedEventArgs args) => await _model.RunAsync();

    private void Stop(object? sender, RoutedEventArgs args) => _model.Stop();
}

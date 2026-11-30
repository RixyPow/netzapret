using System.Net.NetworkInformation;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace NetZapret.Desktop;

public sealed partial class ObservationView : UserControl
{
    public ObservationView() => InitializeComponent();

    private void Reload(object? sender, RoutedEventArgs args) => Refresh();

    internal void Refresh()
    {
        try
        {
            var snapshot = TcpObservation.Read();
            Status.Text = $"Всего соединений — {snapshot.Length}";
            Rows.Text = snapshot.Length == 0 ? "Активных соединений нет." : string.Join(Environment.NewLine,
                snapshot.Take(500).Select(connection => $"{connection.Local} → {connection.Remote}   {connection.State}"));
        }
        catch (NetworkInformationException)
        {
            Rows.Text = string.Empty;
            Status.Text = "Не удалось прочитать список TCP-соединений.";
        }
    }
}

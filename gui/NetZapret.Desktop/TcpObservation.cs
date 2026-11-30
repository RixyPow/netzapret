using System.Net;
using System.Net.NetworkInformation;

namespace NetZapret.Desktop;

internal sealed record TcpObservation(IPEndPoint Local, IPEndPoint Remote, TcpState State)
{
    internal static TcpObservation[] Read() => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
        .Select(connection => new TcpObservation(connection.LocalEndPoint, connection.RemoteEndPoint, connection.State))
        .OrderByDescending(connection => connection.State == TcpState.Established)
        .ThenBy(connection => connection.Local.Port)
        .ToArray();
}

using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Проверка распознавания не-HTTPS узлов (<see cref="BlockKind.NotHttps"/>) при сверке
/// <see cref="BlockKind.Full"/> через живой служебный вход <c>health-in</c> (issue #114, 23.12).
/// </summary>
public sealed class NotHttpsProbeTests
{
    // Минимальный валидный TLS ServerHello (5 Б заголовка 0x16 0x03 0x03 + 2 Б длины + 0x02 ServerHello).
    private static readonly byte[] FakeServerHello = [0x16, 0x03, 0x03, 0x00, 0x04, 0x02, 0x00, 0x00, 0x00];

    // Минимальный TLS Alert (0x15 0x03 0x03 + 2 Б длины + level=2 fatal, desc=112 unrecognized_name).
    private static readonly byte[] FakeTlsAlert = [0x15, 0x03, 0x03, 0x00, 0x02, 0x02, 0x70];

    private static TargetReport FullReport(string host) => new()
    {
        Host = host,
        Tcp = new ProbeOutcome { Ok = false, Started = true, Detail = "нет ответа за 4 с" },
        Tls = new ProbeOutcome { Ok = false },
        Http = new ProbeOutcome { Ok = false, Started = true },
        Data = new ProbeOutcome { Ok = false },
        Kind = BlockKind.Full,
    };

    private static async Task<(TcpListener Listener, int Port, Task Loop)> StartFakeConnectProxy(
        Func<string, byte[]?> replyForTarget,
        CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var loop = Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        var buf = new byte[1024];
                        int n = await stream.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
                        var req = Encoding.ASCII.GetString(buf, 0, n);
                        var firstLine = req.Split('\n')[0].Trim();
                        var parts = firstLine.Split(' ');
                        var target = parts.Length >= 2 ? parts[1] : string.Empty;

                        var ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n");
                        await stream.WriteAsync(ok, cancellationToken).ConfigureAwait(false);

                        // Читаем ClientHello, чтобы имитировать реальный поток.
                        var helloBuf = new byte[1024];
                        _ = await stream.ReadAsync(helloBuf, cancellationToken).ConfigureAwait(false);

                        var payload = replyForTarget(target);
                        if (payload is not null)
                            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                        // Если payload == null — сразу закрываем сокет (EOF, как при ConnectionRefused в sing-box).
                    }
                }, cancellationToken);
            }
        }, cancellationToken);

        await Task.Yield();
        return (listener, port, loop);
    }

    [Fact]
    public async Task Full_converts_to_NotHttps_when_live_tunnel_also_gets_no_tls_bytes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (listener, port, loop) = await StartFakeConnectProxy(
            target => target.StartsWith("1.1.1.1:", StringComparison.Ordinal) ? FakeServerHello : null,
            cts.Token);

        try
        {
            var session = new BlockCheck.Session(cts.Token, port);
            var report = await BlockCheck.ConfirmNotHttpsViaTunnelAsync(
                FullReport("albion1.battleye.com"), session, cts.Token);

            Assert.Equal(BlockKind.NotHttps, report.Kind);
            Assert.Equal(Reach.Unknown, report.Reach);
            Assert.False(report.Actionable);
            Assert.Equal("нет HTTPS", report.Brief());

            var stages = ProbeChain.Of(report);
            Assert.Equal(StageTone.Warn, stages.First(s => s.Name == "TCP").Tone);

            var plan = RoutePlan.For(report, RoutingMode.Direct, desync: true, tunnel: true);
            Assert.Empty(plan.Steps);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await loop;
        }
    }

    [Fact]
    public async Task Full_stays_Full_when_live_tunnel_receives_tls_server_hello_or_alert()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (listener, port, loop) = await StartFakeConnectProxy(
            target => target.StartsWith("1.1.1.1:", StringComparison.Ordinal) ? FakeServerHello : FakeTlsAlert,
            cts.Token);

        try
        {
            var session = new BlockCheck.Session(cts.Token, port);
            var report = await BlockCheck.ConfirmNotHttpsViaTunnelAsync(
                FullReport("blocked.example.com"), session, cts.Token);

            Assert.Equal(BlockKind.Full, report.Kind);
            Assert.Equal(Reach.Closed, report.Reach);
            Assert.True(report.Actionable);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await loop;
        }
    }

    [Fact]
    public async Task Full_stays_Full_when_tunnel_itself_is_dead()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (listener, port, loop) = await StartFakeConnectProxy(
            _ => null, // Туннель не достаёт даже до 1.1.1.1:443.
            cts.Token);

        try
        {
            var session = new BlockCheck.Session(cts.Token, port);
            var report = await BlockCheck.ConfirmNotHttpsViaTunnelAsync(
                FullReport("albion1.battleye.com"), session, cts.Token);

            Assert.Equal(BlockKind.Full, report.Kind);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await loop;
        }
    }
}

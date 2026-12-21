using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class DiscordVoiceProbeTests
{
    [Fact]
    public void Ip_discovery_packet_format_matches_discord_protocol()
    {
        var req = DiscordVoiceProbe.BuildIpDiscoveryRequest(ssrc: 0x01020304);

        Assert.Equal(74, req.Length);
        Assert.Equal(0x00, req[0]);
        Assert.Equal(0x01, req[1]);
        Assert.Equal(0x00, req[2]);
        Assert.Equal(0x46, req[3]);
        Assert.Equal(0x01, req[4]);
        Assert.Equal(0x02, req[5]);
        Assert.Equal(0x03, req[6]);
        Assert.Equal(0x04, req[7]);

        Assert.False(DiscordVoiceProbe.IsIpDiscoveryResponse(req));

        var resp = new byte[74];
        resp[0] = 0x00;
        resp[1] = 0x02;
        resp[2] = 0x00;
        resp[3] = 0x46;
        Assert.True(DiscordVoiceProbe.IsIpDiscoveryResponse(resp));
    }

    [Fact]
    public async Task ProbeUdpAsync_receives_ip_discovery_response_without_leaking_client_ip()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;

        var serve = Task.Run(async () =>
        {
            var incoming = await server.ReceiveAsync();
            var reply = new byte[74];
            reply[0] = 0x00;
            reply[1] = 0x02;
            reply[2] = 0x00;
            reply[3] = 0x46;
            // Подставной «домашний IP» в теле ответа — наружу попадать не должен.
            Encoding.ASCII.GetBytes("203.0.113.77").CopyTo(reply, 8);
            await server.SendAsync(reply, incoming.RemoteEndPoint);
        });

        var udp = await DiscordVoiceProbe.ProbeUdpAsync(IPAddress.Loopback, port, CancellationToken.None);
        await serve;

        Assert.True(udp.Responded);
        Assert.True(udp.RouteReachable);
        Assert.Contains("ответ IP Discovery", udp.Detail);
        Assert.DoesNotContain("203.0.113.77", udp.Detail);

        var full = new DiscordVoiceProbeResult(
            "162.159.128.235",
            ControlViaTunnel: false,
            [new VoiceControlResult(443, true, true, "TLS 1.3", 40, "TCP ок (15 мс), TLS 1.3 ок (40 мс)")],
            udp,
            DiscordVoiceProbe.Diagnose(IPAddress.Parse("162.159.128.235"),
                [new VoiceControlResult(443, true, true, "TLS 1.3", 40, "ok")], udp));

        var formatted = full.Format();
        Assert.DoesNotContain("203.0.113.77", formatted);
        Assert.Contains("отвечают", formatted);
    }

    [Fact]
    public void Diagnose_distinguishes_dns_tcp_tls_and_udp_failures()
    {
        var ip = IPAddress.Parse("162.159.128.235");

        Assert.Contains("не разрешилось", DiscordVoiceProbe.Diagnose(null, [], null));
        Assert.Contains("закрыт по TCP", DiscordVoiceProbe.Diagnose(ip, [new VoiceControlResult(443, false, false, null, 2500, "timeout")], null));
        Assert.Contains("режется на TLS", DiscordVoiceProbe.Diagnose(ip, [new VoiceControlResult(443, true, false, null, 2500, "tls timeout")], null));
        Assert.Contains("UDP звука не проходит", DiscordVoiceProbe.Diagnose(
            ip,
            [new VoiceControlResult(443, true, true, "TLS 1.3", 50, "ok")],
            new VoiceUdpResult("104.29.150.203:19295", false, false, 2500, "тишина")));
        Assert.Contains("маршрут UDP отвечают", DiscordVoiceProbe.Diagnose(
            ip,
            [new VoiceControlResult(443, true, true, "TLS 1.3", 50, "ok")],
            new VoiceUdpResult("104.29.150.203:19295", false, true, 30, "порт закрыт")));

        Assert.Contains("updates.discord.com режется на TLS", DiscordVoiceProbe.Diagnose(
            ip,
            [new VoiceControlResult(443, true, true, "TLS 1.3", 50, "ok")],
            udp: null,
            gateway: new VoiceControlResult(443, true, true, "TLS 1.3", 50, "ok"),
            updates: new VoiceControlResult(443, true, false, null, 2500, "TLS таймаут")));

        Assert.Contains("updates.discord.com закрыт по TCP", DiscordVoiceProbe.Diagnose(
            ip,
            [new VoiceControlResult(443, true, true, "TLS 1.3", 50, "ok")],
            udp: null,
            gateway: null,
            updates: new VoiceControlResult(443, false, false, null, 2500, "TCP таймаут")));
    }

    [Fact]
    public void Format_includes_updates_probe_and_voice_report_shows_update_failures_without_calls()
    {
        var probe = new DiscordVoiceProbeResult(
            "162.159.128.235",
            ControlViaTunnel: false,
            [new VoiceControlResult(443, true, true, "TLS 1.3", 40, "TCP ок (15 мс), TLS 1.3 ок (40 мс)")],
            Udp: null,
            Verdict: "ok",
            ResolvedGatewayIp: "162.159.135.234",
            GatewayViaTunnel: false,
            Gateway: new VoiceControlResult(443, true, true, "TLS 1.3", 55, "TCP ок (18 мс), TLS 1.3 ок (55 мс)"),
            ResolvedUpdatesIp: "162.159.137.232",
            UpdatesViaTunnel: false,
            Updates: new VoiceControlResult(443, true, true, "TLS 1.3", 612, "TCP ок (20 мс), TLS 1.3 ок (612 мс)"));

        var formatted = probe.Format();
        Assert.Contains("updates.discord.com → 162.159.137.232", formatted);
        Assert.Contains("обновления Discord (updates.discord.com:443): TCP ок (20 мс), TLS 1.3 ок (612 мс)", formatted);

        var dir = Path.Combine(Path.GetTempPath(), "nz-vp-upd-" + Guid.NewGuid().ToString("N"));
        var logsDir = Path.Combine(dir, "discord", "logs");
        Directory.CreateDirectory(logsDir);
        try
        {
            File.WriteAllLines(Path.Combine(logsDir, "renderer_js.log"),
            [
                "[2026-12-21 10:00:00.000] [info] update-failure #1",
                "[2026-12-21 10:01:00.000] [info] update-failure #2",
            ]);

            var (reportText, found) = Core.Services.DiscordVoiceLearn.Report(appData: dir, root: dir);
            Assert.True(found);
            Assert.Contains("ошибок обновления (update-failure) в хвосте журнала: 2", reportText);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}

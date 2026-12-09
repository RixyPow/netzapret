using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace NetZapret.Proxy;

/// <summary>Результат пробы одного TCP/TLS-порта управляющего канала голоса Discord.</summary>
public sealed record VoiceControlResult(
    int Port,
    bool TcpOk,
    bool TlsOk,
    string? TlsProtocol,
    int ElapsedMs,
    string Detail);

/// <summary>Результат пробы UDP-канала звука (74-байтный пакет Discord IP Discovery).</summary>
public sealed record VoiceUdpResult(
    string Target,
    bool Responded,
    bool RouteReachable,
    int ElapsedMs,
    string Detail);

/// <summary>Итог живой пробы голоса Discord для <c>voice.txt</c> в отчёте поддержки.</summary>
public sealed record DiscordVoiceProbeResult(
    string? ResolvedControlIp,
    bool ControlViaTunnel,
    IReadOnlyList<VoiceControlResult> Control,
    VoiceUdpResult? Udp,
    string Verdict)
{
    public string Format()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Живая проба голоса Discord (по текущему маршруту)");

        if (ResolvedControlIp is null)
        {
            sb.AppendLine($"  {DiscordVoiceProbe.ControlHost}: не разрешилось системным DNS");
        }
        else
        {
            var via = ControlViaTunnel ? "подменный, через VPN (TUN)" : "настоящий, мимо VPN (десинк/напрямую)";
            sb.AppendLine($"  {DiscordVoiceProbe.ControlHost} → {ResolvedControlIp} ({via})");
        }

        foreach (var c in Control)
            sb.AppendLine($"  управляющий канал ({DiscordVoiceProbe.ControlSni}:{c.Port}): {c.Detail}");

        if (Udp is not null)
            sb.AppendLine($"  UDP звука ({Udp.Target}): {Udp.Detail}");
        else
            sb.AppendLine("  UDP звука: не проверялся (в журнале Discord нет недавнего ip:port)");

        sb.AppendLine($"  итог пробы: {Verdict}");
        return sb.ToString();
    }
}

/// <summary>
/// Живая проба голоса Discord без звонка: проверяет управляющий TCP/TLS-канал
/// (<c>*.discord.media</c> на портах 443 и 2083) и 74-байтный пакет
/// Discord UDP IP Discovery на последний голосовой сервер из журнала Discord.
/// </summary>
/// <remarks>
/// Внешний IP клиента из ответа IP Discovery никогда не читается и не записывается
/// в отчёт — фиксируется только факт ответа и задержка.
/// </remarks>
public static class DiscordVoiceProbe
{
    public const string ControlHost = "discord.media";
    public const string ControlSni = "finland1234.discord.media";
    public static readonly int[] ControlPorts = [443, 2083];

    private static readonly TimeSpan StepTimeout = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(6);

    /// <summary>Собирает 74-байтный запрос Discord Voice IP Discovery (Type=1, Length=70).</summary>
    public static byte[] BuildIpDiscoveryRequest(uint ssrc = 1)
    {
        var packet = new byte[74];
        packet[0] = 0x00;
        packet[1] = 0x01; // Request
        packet[2] = 0x00;
        packet[3] = 0x46; // Length = 70
        packet[4] = (byte)(ssrc >> 24);
        packet[5] = (byte)(ssrc >> 16);
        packet[6] = (byte)(ssrc >> 8);
        packet[7] = (byte)ssrc;
        return packet;
    }

    /// <summary>Проверяет заголовок ответа Discord Voice IP Discovery (Type=2, Length=70), не читая IP клиента.</summary>
    public static bool IsIpDiscoveryResponse(ReadOnlySpan<byte> packet) =>
        packet.Length >= 74
        && packet[0] == 0x00
        && packet[1] == 0x02
        && packet[2] == 0x00
        && packet[3] == 0x46;

    /// <summary>Выполняет живую пробу голоса Discord по текущему маршруту машины.</summary>
    public static async Task<DiscordVoiceProbeResult> RunAsync(
        IPAddress? udpTarget,
        int udpPort,
        CancellationToken cancellationToken = default)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TotalBudget);
        var token = budget.Token;

        IPAddress? controlIp = null;
        try
        {
            var resolved = await Dns.GetHostAddressesAsync(ControlHost, token).ConfigureAwait(false);
            controlIp = resolved.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? resolved.FirstOrDefault();
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Не разрешилось — отразится в итоге.
        }

        bool viaTunnel = controlIp is not null && IsFakeIp(controlIp);

        var controlTasks = controlIp is null
            ? Array.Empty<Task<VoiceControlResult>>()
            : ControlPorts.Select(p => ProbeControlPortAsync(controlIp, p, token)).ToArray();

        Task<VoiceUdpResult>? udpTask = udpTarget is not null && udpPort is > 0 and <= 65535
            ? ProbeUdpAsync(udpTarget, udpPort, token)
            : null;

        var controlResults = controlTasks.Length > 0
            ? await Task.WhenAll(controlTasks).ConfigureAwait(false)
            : Array.Empty<VoiceControlResult>();

        var udpResult = udpTask is not null
            ? await udpTask.ConfigureAwait(false)
            : null;

        var verdict = Diagnose(controlIp, controlResults, udpResult);
        return new DiscordVoiceProbeResult(controlIp?.ToString(), viaTunnel, controlResults, udpResult, verdict);
    }

    /// <summary>Проба одного UDP-адреса пакетом Discord IP Discovery (74 Б).</summary>
    internal static async Task<VoiceUdpResult> ProbeUdpAsync(
        IPAddress target,
        int port,
        CancellationToken cancellationToken)
    {
        var label = $"{target}:{port}";
        using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        step.CancelAfter(StepTimeout);

        var sw = Stopwatch.StartNew();
        try
        {
            using var udp = new UdpClient(target.AddressFamily);
            udp.Connect(target, port);

            var request = BuildIpDiscoveryRequest();
            await udp.SendAsync(request, step.Token).ConfigureAwait(false);

            var received = await udp.ReceiveAsync(step.Token).ConfigureAwait(false);
            sw.Stop();
            int ms = (int)sw.ElapsedMilliseconds;

            if (IsIpDiscoveryResponse(received.Buffer))
                return new VoiceUdpResult(label, Responded: true, RouteReachable: true, ms, $"ответ IP Discovery за {ms} мс");

            return new VoiceUdpResult(label, Responded: true, RouteReachable: true, ms, $"ответ UDP ({received.Buffer.Length} Б) за {ms} мс");
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
        {
            sw.Stop();
            int ms = (int)sw.ElapsedMilliseconds;
            // ICMP Port Unreachable означает, что UDP-пакет дошёл до узла, но старый динамический порт уже закрыт.
            return new VoiceUdpResult(label, Responded: false, RouteReachable: true, ms, $"порт закрыт сервером (маршрут UDP жив, {ms} мс)");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            return new VoiceUdpResult(label, Responded: false, RouteReachable: false, (int)sw.ElapsedMilliseconds, "тишина (таймаут 2,5 с — UDP не доходит или порт молчит)");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            return new VoiceUdpResult(label, Responded: false, RouteReachable: false, (int)sw.ElapsedMilliseconds, "ошибка: " + ex.GetBaseException().Message);
        }
    }

    private static async Task<VoiceControlResult> ProbeControlPortAsync(
        IPAddress target,
        int port,
        CancellationToken cancellationToken)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        step.CancelAfter(StepTimeout);

        var sw = Stopwatch.StartNew();
        bool tcpOk = false;

        try
        {
            using var client = new TcpClient(target.AddressFamily);
            await client.ConnectAsync(target, port, step.Token).ConfigureAwait(false);
            tcpOk = true;
            int tcpMs = (int)sw.ElapsedMilliseconds;

            using var ssl = new SslStream(
                client.GetStream(),
                leaveInnerStreamOpen: false,
                userCertificateValidationCallback: static (_, _, _, _) => true);

            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = ControlSni,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }, step.Token).ConfigureAwait(false);

            sw.Stop();
            int totalMs = (int)sw.ElapsedMilliseconds;
            var proto = ssl.SslProtocol switch
            {
                SslProtocols.Tls13 => "TLS 1.3",
                SslProtocols.Tls12 => "TLS 1.2",
                _ => ssl.SslProtocol.ToString(),
            };

            return new VoiceControlResult(port, TcpOk: true, TlsOk: true, proto, totalMs, $"TCP ок ({tcpMs} мс), {proto} ок ({totalMs} мс)");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            var detail = tcpOk
                ? "TCP ок, TLS таймаут (режут рукопожатие по имени *.discord.media)"
                : "TCP таймаут (адрес или порт закрыт)";
            return new VoiceControlResult(port, tcpOk, TlsOk: false, null, (int)sw.ElapsedMilliseconds, detail);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            var msg = ex.GetBaseException().Message.Trim();
            if (msg.Length > 100)
                msg = msg[..100] + "…";

            var detail = tcpOk
                ? $"TCP ок, TLS отказ ({msg})"
                : $"TCP отказ ({msg})";
            return new VoiceControlResult(port, tcpOk, TlsOk: false, null, (int)sw.ElapsedMilliseconds, detail);
        }
    }

    internal static string Diagnose(
        IPAddress? controlIp,
        IReadOnlyList<VoiceControlResult> control,
        VoiceUdpResult? udp)
    {
        if (controlIp is null)
            return "имя discord.media не разрешилось — проверьте DNS";

        bool anyTcp = control.Any(c => c.TcpOk);
        bool anyTls = control.Any(c => c.TlsOk);

        if (!anyTcp)
            return "управляющий канал *.discord.media закрыт по TCP (десинк не пробьёт, нужен VPN)";

        if (!anyTls)
            return "управляющий канал *.discord.media режется на TLS (до звука дело не доходит)";

        if (udp is null)
            return "управляющий канал *.discord.media отвечает (для проверки UDP звука нужен недавний звонок в журнале Discord)";

        if (udp.Responded)
            return "управляющий канал *.discord.media и UDP звука отвечают";

        if (udp.RouteReachable)
            return "управляющий канал и маршрут UDP отвечают (старый порт звонка уже закрыт сервером)";

        return "управляющий канал *.discord.media отвечает, но UDP звука не проходит (таймаут)";
    }

    private static bool IsFakeIp(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork)
            return false;

        var b = ip.GetAddressBytes();
        return b[0] == 198 && (b[1] & 0xFE) == 18;
    }
}

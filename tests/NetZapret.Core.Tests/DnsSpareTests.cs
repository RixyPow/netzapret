using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Запасной резолвер движка (25.10): умер Comss DNS, и при пути «напрямую»
/// каждое имя ждало 11–12 с, а «Главная» и «Диагностика» молчали.
/// </summary>
public sealed class DnsSpareTests
{
    [Theory]
    [InlineData("83.220.169.155", "8.8.4.4")]
    [InlineData("9.9.9.10", "8.8.4.4")]
    [InlineData("8.8.4.4", "1.1.1.1")]
    [InlineData("8.8.8.8", "1.1.1.1")]
    [InlineData(null, "8.8.4.4")]
    public void TheSpareBelongsToSomeoneElse(string? primary, string spare) =>
        Assert.Equal(spare, DnsSpare.For(primary).TlsAddress);

    [Fact]
    public void ChosenSpareOverridesAutoUnlessItMatchesPrimaryOrIsUnknown()
    {
        // Явно выбранный запасной берётся, пока он не совпадает с основным.
        Assert.Equal("9.9.9.10", DnsSpare.For("8.8.4.4", "9.9.9.10").TlsAddress);
        Assert.Equal("1.1.1.1", DnsSpare.For("9.9.9.10", "1.1.1.1").TlsAddress);

        // Совпал с основным или неизвестен (нет в DnsSurvey с DoH) — откат на авто.
        Assert.Equal("1.1.1.1", DnsSpare.For("8.8.4.4", "8.8.4.4").TlsAddress);
        Assert.Equal("8.8.4.4", DnsSpare.For("9.9.9.10", "9.9.9.10").TlsAddress);
        Assert.Equal("8.8.4.4", DnsSpare.For("9.9.9.10", "10.0.0.53").TlsAddress);

        // DnsEngine с выбранным запасным кладёт его в remote-spare.
        var compiled = DnsEngine.Compile(
            new NetZapret.Core.AppSettings { DnsServer = "8.8.4.4", SpareDnsServer = "9.9.9.10" },
            ["192.168.1.1/32"],
            new Dictionary<string, string>(),
            new EngineKeys("a", "b", "c"));
        using var doc = System.Text.Json.JsonDocument.Parse(compiled.Json);
        var spare = doc.RootElement.GetProperty("dns").GetProperty("servers").EnumerateArray()
            .First(s => s.GetProperty("tag").GetString() == SingBoxOptions.DnsSpareTag);
        Assert.Equal("9.9.9.10", spare.GetProperty("server").GetString());
        Assert.Equal("dns10.quad9.net", spare.GetProperty("tls").GetProperty("server_name").GetString());
    }

    [Fact]
    public void AResolverIsNamedWithItsAddress()
    {
        Assert.Equal("Comss.one (83.220.169.155)", DnsSpare.Describe("83.220.169.155"));
        Assert.Equal("10.0.0.53", DnsSpare.Describe("10.0.0.53"));
    }

    /// <summary>Надзор узнаёт запасной из конфига — того, с которым поднят движок.</summary>
    [Fact]
    public void TheSpareIsReadFromTheConfig()
    {
        var engine = RuleSetLoader.Load("""
            mode: selective
            rules: []
            """);

        var json = new SingBoxConfigCompiler().Compile(engine.RuleSet, [], new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsServer = "83.220.169.155",
            DnsServerName = "dns.comss.one",
            DnsSpare = DnsSpare.For("83.220.169.155"),
        }).Json;

        var path = Path.Combine(Path.GetTempPath(), $"netzapret-spare-{Guid.NewGuid():N}.json");

        try
        {
            File.WriteAllText(path, json);

            var upstream = DnsUpstream.FromConfig(path)!;

            Assert.Equal("83.220.169.155", upstream.Server);
            Assert.Equal("8.8.4.4", upstream.Spare!.Server);
            Assert.Equal("dns.google", upstream.Spare.Name);
            Assert.Equal("https", upstream.Spare.Type);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(true, false, false, false, DnsLadder.Step.Direct)]
    [InlineData(true, true, true, true, DnsLadder.Step.Direct)]
    [InlineData(false, true, true, true, DnsLadder.Step.Tcp)]
    [InlineData(false, false, true, true, DnsLadder.Step.Spare)]
    [InlineData(false, false, false, true, DnsLadder.Step.Tunnel)]
    [InlineData(false, false, false, false, DnsLadder.Step.None)]
    public void TheLadderGoesDirectTcpSpareTunnel(bool direct, bool tcp, bool spare, bool tunnel, DnsLadder.Step expected) =>
        Assert.Equal(expected, DnsLadder.Choose(direct, tcp, spare, tunnel));

    [Fact]
    public void TheNoticeSaysWhoIsAsked()
    {
        const string comss = "Comss.one (83.220.169.155)";
        const string google = "Google (8.8.4.4)";

        Assert.Null(DnsLadder.Notice(DnsLadder.Step.Direct, comss, google));
        Assert.Equal($"резолвер {comss} не отвечает — имена спрашиваются у запасного {google}",
            DnsLadder.Notice(DnsLadder.Step.Spare, comss, google));
        var none = DnsLadder.Notice(DnsLadder.Step.None, comss, google);
        Assert.Contains($"запасной {google} тоже", none);
        Assert.DoesNotContain("TCP", none);
        Assert.DoesNotContain("запасной", DnsLadder.Notice(DnsLadder.Step.None, comss, null));
    }

    /// <summary>«Диагностика» судит по замеру надзора, а не по настройкам.</summary>
    [Fact]
    public void DoctorTellsWhatTheEngineResolverDoes()
    {
        static SupervisorState State(string? notice, bool down, int pid) => new()
        {
            SupervisorProcessId = pid,
            StartedAt = DateTimeOffset.Now,
            Services =
            [
                new ServiceState { Name = "sing-box", Health = ServiceHealth.Healthy, DnsNotice = notice, DnsDown = down },
            ],
        };

        int alive = Environment.ProcessId;

        Assert.Null(Doctor.EngineDns(State(null, false, alive)));
        Assert.Null(Doctor.EngineDns(null));

        var spare = Doctor.EngineDns(State("резолвер X не отвечает — имена спрашиваются у запасного Y", false, alive))!;
        Assert.Equal(DoctorLevel.Warn, spare.Level);
        Assert.StartsWith("Резолвер X не отвечает", spare.Text);

        Assert.Equal(DoctorLevel.Bad, Doctor.EngineDns(State("резолвер X не отвечает — имена не разрешаются", true, alive))!.Level);
    }

    /// <summary>
    /// Отчёт NZ-CB0469 (12.12): при локальной блокировке исходящего DNS (WSAEACCES / 10013,
    /// например Cloudflare WARP / WFP / антивирус) DnsSurvey отмечает FW BLOCK, DnsLadder
    /// выдаёт [NZ-FW-BLOCKED], Doctor не советует менять резолвер, а ProblemDetector не шлёт тост.
    /// </summary>
    [Fact]
    public void FirewallBlockedDnsProbeExplainsCauseAndSkipsReportToast()
    {
        var denied = new HttpRequestException("denied", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.AccessDenied));
        var refused = new HttpRequestException("refused", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));

        Assert.Equal(DnsSurvey.FirewallBlocked, DnsSurvey.Classify(denied));
        Assert.Equal("SYN DROP", DnsSurvey.Classify(refused));
        Assert.Equal("TLS DROP", DnsSurvey.Classify(new System.Security.Authentication.AuthenticationException("mitm")));

        var notice = DnsLadder.Notice(DnsLadder.Step.None, "Google (8.8.4.4)", "Cloudflare (1.1.1.1)", blockedByFirewall: true);
        Assert.NotNull(notice);
        Assert.Contains(DnsLadder.FirewallBlockedCode, notice);
        Assert.Contains("Cloudflare WARP", notice);
        Assert.DoesNotContain("выберите другой", notice, StringComparison.OrdinalIgnoreCase);

        var state = new SupervisorState
        {
            SupervisorProcessId = Environment.ProcessId,
            StartedAt = DateTimeOffset.Now,
            Services =
            [
                new ServiceState { Name = DnsEngine.ServiceName, Health = ServiceHealth.Healthy, DnsNotice = notice, DnsDown = true },
            ],
        };

        var check = Doctor.EngineDns(state);
        Assert.NotNull(check);
        Assert.Equal(DoctorLevel.Bad, check.Level);
        Assert.False(check.OfferReport);
        Assert.DoesNotContain("Выберите другой резолвер", check.Text);

        Assert.Null(ProblemDetector.DetectFromState(state, supervisorAlive: true));
    }

    /// <summary>
    /// Отчёт NZ-DA0B43 (24.12): при полном обрыве прямого интернета на ПК (контрольные узлы
    /// не отвечают по TCP) DnsLadder выдаёт [NZ-NO-INTERNET], Doctor не советует менять резолвер,
    /// а ProblemDetector не дёргает всплывающее предложение отправить отчёт.
    /// </summary>
    [Fact]
    public void NoInternetDnsDownExplainsOutageAndSkipsReportToast()
    {
        var notice = DnsLadder.Notice(
            DnsLadder.Step.None,
            "Cloudflare (1.1.1.1)",
            "Google (8.8.4.4)",
            blockedByFirewall: false,
            noInternet: true);

        Assert.NotNull(notice);
        Assert.Contains(DnsLadder.NoInternetCode, notice);
        Assert.Contains("прямого выхода в интернет", notice);
        Assert.DoesNotContain("выберите другой", notice, StringComparison.OrdinalIgnoreCase);

        var state = new SupervisorState
        {
            SupervisorProcessId = Environment.ProcessId,
            StartedAt = DateTimeOffset.Now,
            Services =
            [
                new ServiceState { Name = DnsEngine.ServiceName, Health = ServiceHealth.Healthy, DnsNotice = notice, DnsDown = true },
            ],
        };

        var check = Doctor.EngineDns(state);
        Assert.NotNull(check);
        Assert.Equal(DoctorLevel.Bad, check.Level);
        Assert.False(check.OfferReport);
        Assert.DoesNotContain("Выберите другой резолвер", check.Text);

        Assert.Null(ProblemDetector.DetectFromState(state, supervisorAlive: true));
    }

    /// <summary>
    /// Отчёт NZ-0B7883 (25.12): при отказе DNS рядом с поднятым чужим VPN-туннелем
    /// DnsLadder называет чужой туннель, Doctor не предлагает менять резолвер, а
    /// ProblemDetector не поднимает всплывающий тост отчёта.
    /// </summary>
    [Fact]
    public void ForeignTunnelDnsDownExplainsConflictAndSkipsReportToast()
    {
        var notice = DnsLadder.Notice(
            DnsLadder.Step.None,
            "Alibaba (223.5.5.5)",
            "Google (8.8.4.4)",
            foreignTunnel: "Tailscale (Tailscale Tunnel)");

        Assert.NotNull(notice);
        Assert.Contains(DnsLadder.ForeignTunnelMarker, notice);
        Assert.Contains("Tailscale", notice);
        Assert.DoesNotContain("выберите другой", notice, StringComparison.OrdinalIgnoreCase);

        var state = new SupervisorState
        {
            SupervisorProcessId = Environment.ProcessId,
            StartedAt = DateTimeOffset.Now,
            Services =
            [
                new ServiceState { Name = DnsEngine.ServiceName, Health = ServiceHealth.Healthy, DnsNotice = notice, DnsDown = true },
            ],
        };

        var check = Doctor.EngineDns(state);
        Assert.NotNull(check);
        Assert.Equal(DoctorLevel.Bad, check.Level);
        Assert.False(check.OfferReport);
        Assert.DoesNotContain("Выберите другой резолвер", check.Text);

        Assert.Null(ProblemDetector.DetectFromState(state, supervisorAlive: true));
    }

    /// <summary>
    /// Ошибка проверки X.509-сертификата (подмена сертификата провайдером, роутером или
    /// антивирусом — отчёт NZ-2C3C98, 14.12) классифицируется как CERT, отдельно от TLS DROP.
    /// </summary>
    [Fact]
    public void CertificateErrorsClassifyAsCertSeparatelyFromTlsDrop()
    {
        var certEx = new HttpRequestException(
            "ssl failed",
            new System.Security.Authentication.AuthenticationException(
                "The remote certificate is invalid according to the validation procedure: RemoteCertificateNameMismatch"));
        var plainTls = new System.Security.Authentication.AuthenticationException("handshake reset");

        Assert.Equal(DnsSurvey.CertError, DnsSurvey.Classify(certEx));
        Assert.Equal("TLS DROP", DnsSurvey.Classify(plainTls));
    }

    /// <summary>
    /// Отчёт NZ-035D40 (14.12, МГТС): свежий обзор уже пометил 8.8.4.4 и 1.1.1.1 как Blocked (TIMEOUT),
    /// поэтому запасной для Яндекса (77.88.8.8) должен автоматически перепрыгнуть на живой Quad9 (9.9.9.9).
    /// </summary>
    [Fact]
    public void AutoFor_skips_fresh_blocked_resolvers_and_keeps_udp_spoofed_doh()
    {
        var now = new DateTime(2026, 12, 14, 18, 51, 0);

        var mgts = new Dictionary<string, ResolverVerdict>
        {
            ["8.8.4.4"] = new(ResolverVerdictKind.Blocked, "TIMEOUT", now.AddDays(-1)),
            ["1.1.1.1"] = new(ResolverVerdictKind.Blocked, "TIMEOUT", now.AddDays(-1)),
            ["9.9.9.9"] = new(ResolverVerdictKind.Untouched, "", now.AddDays(-1)),
            ["94.140.14.14"] = new(ResolverVerdictKind.Untouched, "", now.AddDays(-1)),
            ["77.88.8.8"] = new(ResolverVerdictKind.Untouched, "", now.AddDays(-1)),
        };

        Assert.Equal("9.9.9.9", DnsSpare.AutoFor("77.88.8.8", mgts, now).TlsAddress);

        // Если и Quad9 заблокирован — берёт AdGuard (94.140.14.14).
        mgts["9.9.9.9"] = new(ResolverVerdictKind.Blocked, "TLS DROP", now.AddHours(-2));
        Assert.Equal("94.140.14.14", DnsSpare.AutoFor("77.88.8.8", mgts, now).TlsAddress);

        // UdpSpoofed означает подмену только UDP/53 — DoH работает, кандидат пригоден.
        var udpSpoofed = new Dictionary<string, ResolverVerdict>
        {
            ["8.8.4.4"] = new(ResolverVerdictKind.UdpSpoofed, "5/5", now.AddHours(-1)),
        };
        Assert.Equal("8.8.4.4", DnsSpare.AutoFor("77.88.8.8", udpSpoofed, now).TlsAddress);

        // Устаревший вердикт (> 7 дней) не отсекает Google.
        var stale = new Dictionary<string, ResolverVerdict>
        {
            ["8.8.4.4"] = new(ResolverVerdictKind.Blocked, "TIMEOUT", now.AddDays(-8)),
        };
        Assert.Equal("8.8.4.4", DnsSpare.AutoFor("77.88.8.8", stale, now).TlsAddress);

        // Ручной выбор запасного не перебивается автовыбором.
        Assert.Equal("94.140.14.14", DnsSpare.For("77.88.8.8", "94.140.14.14", mgts, now).TlsAddress);
    }

    /// <summary>
    /// Отчёт NZ-F20869 (31.12): при недоступности зарубежных контрольных IP и живых российских
    /// («белые списки» / сбой зарубежного канала) DnsLadder выдаёт [NZ-FOREIGN-BLOCKED] с советом
    /// выбрать российский DoH, Doctor не добавляет повторный совет, а ProblemDetector не дёргает тост отчёта.
    /// </summary>
    [Fact]
    public void ForeignBlockedDnsDownExplainsWhitelistAndSkipsReportToast()
    {
        var notice = DnsLadder.Notice(
            DnsLadder.Step.None,
            "Google (8.8.4.4)",
            "Cloudflare (1.1.1.1)",
            foreignBlocked: true);

        Assert.NotNull(notice);
        Assert.Contains(DnsLadder.ForeignBlockedCode, notice);
        Assert.Contains("77.88.8.8", notice);
        Assert.Contains("белые списки", notice);

        var (title, advice) = EngineErrors.DescribeKnownCode(DnsLadder.ForeignBlockedCode);
        Assert.Contains("белые списки", title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("77.88.8.8", advice, StringComparison.OrdinalIgnoreCase);

        var state = new SupervisorState
        {
            SupervisorProcessId = Environment.ProcessId,
            StartedAt = DateTimeOffset.Now,
            Services =
            [
                new ServiceState { Name = "sing-box", Health = ServiceHealth.Healthy, DnsNotice = notice, DnsDown = true },
            ],
        };

        var check = Doctor.EngineDns(state);
        Assert.NotNull(check);
        Assert.Equal(DoctorLevel.Bad, check.Level);
        Assert.False(check.OfferReport);
        Assert.DoesNotContain("Выберите другой резолвер", check.Text);

        Assert.Null(ProblemDetector.DetectFromState(state, supervisorAlive: true));
    }
}
